using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Truestep.Record.Com;

/// <summary>
/// Declares which COM interface a hand-written [ComImport] interface claims to be. The IID unit test
/// (tests/Truestep.Record.Com.Tests/IidManifestTests) looks the name up in its manifest of known IIDs and compares the [Guid].
/// CsWin32-generated interfaces (namespace Windows.Win32.*) need no attribute: their type name is the COM name.
/// </summary>
[AttributeUsage(AttributeTargets.Interface)]
public sealed class ComContractAttribute(string comName) : Attribute
{
    public string ComName { get; } = comName;
}

/// <summary>
/// Raw IDispatch for late binding without PIAs. Hand-written because neither System.Runtime.InteropServices.ComTypes
/// nor a marshaling-friendly CsWin32 projection gives us IDispatch with ComTypes.ITypeInfo / raw DISPPARAMS.
/// The IID is verified by the unit test against CsWin32's Windows.Win32.System.Com.IDispatch.
/// </summary>
[ComImport, Guid("00020400-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[ComContract("IDispatch")]
internal interface IDispatchRaw
{
    [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
    [PreserveSig] int GetTypeInfo(uint iTInfo, int lcid, [MarshalAs(UnmanagedType.Interface)] out ITypeInfo? ppTInfo);
    [PreserveSig] int GetIDsOfNames(ref Guid riid, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] names,
        uint cNames, int lcid, [Out, MarshalAs(UnmanagedType.LPArray)] int[] rgDispId);
    [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, int lcid, ushort wFlags, ref DISPPARAMS pDispParams,
        IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);
}

/// <summary>
/// Late-bound property get / method call through IDispatch with a per-kind DISPID cache.
/// Results are typed by ownership: <see cref="OpenObject"/> returns an owner (must be disposed or given to a ComScope),
/// <see cref="GetValue"/> returns a scalar and refuses COM objects — so an object result can never be silently dropped.
/// </summary>
public static class Dispatch
{
    public const ushort DISPATCH_METHOD = 1, DISPATCH_PROPERTYGET = 2;
    private const int LOCALE_USER_DEFAULT = 0x0400;
    private const int VariantSize = 24; // sizeof(VARIANT) on x64 (16 on x86)
    private static readonly Dictionary<string, int> DispIdCache = new();
    private static readonly object CacheLock = new();

    [DllImport("oleaut32.dll")] private static extern int VariantClear(IntPtr pvarg);

    /// <summary>Property get (or parameterless method) returning a COM object. Null if the property is Nothing.</summary>
    /// <remarks>Deliberately no <c>params object[]</c>: CA2000 assumes a call that receives an <c>object</c>/array argument may
    /// wrap it and stops tracking the result, so a dropped owner would no longer break the build. Use <see cref="OpenObjectWithArgs"/>
    /// for indexed properties.</remarks>
    public static IComOwner<object>? OpenObject(ComBorrowed<object> target, string kind, string name)
        => OpenObjectWithArgs(target, kind, name, Array.Empty<object?>());

    /// <summary><see cref="OpenObject"/> with arguments (e.g. <c>Worksheets.Item(1)</c>).</summary>
    public static IComOwner<object>? OpenObjectWithArgs(ComBorrowed<object> target, string kind, string name, object?[] args)
    {
        var r = Invoke(target, kind, name, DISPATCH_PROPERTYGET | DISPATCH_METHOD, args);
        if (r is null) return null;
        if (r is ComRef<object> owner) return owner;
        throw new InvalidCastException($"{kind}.{name} returned a {r.GetType().Name}, not a COM object (use GetValue)");
    }

    /// <summary>Property get returning a scalar (string, double, bool, int, DateTime, object[,] ...). Throws for COM objects.</summary>
    public static object? GetValue(ComBorrowed<object> target, string kind, string name, params object?[] args)
    {
        var r = Invoke(target, kind, name, DISPATCH_PROPERTYGET | DISPATCH_METHOD, args);
        if (r is ComRef<object> owner)
        {
            owner.Dispose();
            throw new InvalidCastException($"{kind}.{name} returned a COM object (use OpenObject)");
        }
        return r;
    }

    /// <summary>Returns either a scalar or (for VT_DISPATCH / VT_UNKNOWN) a <see cref="ComRef{T}"/> owned by the caller.</summary>
    private static unsafe object? Invoke(ComBorrowed<object> target, string kind, string name, ushort flags, object?[] args)
    {
        var disp = (IDispatchRaw)target.Value; // cast = QI on the same RCW, no new count
        int dispId = GetDispId(disp, kind, name);
        int n = args.Length;
        IntPtr argv = n > 0 ? Marshal.AllocCoTaskMem(VariantSize * n) : IntPtr.Zero;
        IntPtr result = Marshal.AllocCoTaskMem(VariantSize);
        try
        {
            new Span<byte>((void*)result, VariantSize).Clear();
            for (int i = 0; i < n; i++) // reversed order
                Marshal.GetNativeVariantForObject(args[n - 1 - i], argv + i * VariantSize);
            var dp = new DISPPARAMS { rgvarg = argv, cArgs = n, cNamedArgs = 0, rgdispidNamedArgs = IntPtr.Zero };
            var iid = Guid.Empty;
            int hr = disp.Invoke(dispId, ref iid, LOCALE_USER_DEFAULT, flags, ref dp, result, IntPtr.Zero, IntPtr.Zero);
            if (hr < 0) throw new COMException($"{kind}.{name} failed", hr);
            ushort vt = *(ushort*)result;
            const ushort VT_UNKNOWN = 13, VT_DISPATCH = 9;
            if (vt is VT_DISPATCH or VT_UNKNOWN)
                return Com.CreateFromIUnknown(*(IntPtr*)((byte*)result + 8), $"{kind}.{name}"); // +1 RCW count; VariantClear drops the native ref
            return Marshal.GetObjectForNativeVariant(result);
        }
        finally
        {
            VariantClear(result);
            Marshal.FreeCoTaskMem(result);
            for (int i = 0; i < n; i++) VariantClear(argv + i * VariantSize);
            if (argv != IntPtr.Zero) Marshal.FreeCoTaskMem(argv);
        }
    }

    private static int GetDispId(IDispatchRaw disp, string kind, string name)
    {
        var key = kind + "." + name;
        lock (CacheLock) if (DispIdCache.TryGetValue(key, out var id)) return id;
        var ids = new int[1];
        var iid = Guid.Empty;
        int hr = disp.GetIDsOfNames(ref iid, new[] { name }, 1, LOCALE_USER_DEFAULT, ids);
        if (hr < 0) throw new COMException($"GetIDsOfNames({key})", hr);
        lock (CacheLock) DispIdCache[key] = ids[0];
        return ids[0];
    }

    /// <summary>IDispatch::GetTypeInfo(0) → owner of the ITypeInfo (null if the object has none).</summary>
    public static IComOwner<ITypeInfo>? OpenTypeInfo(ComBorrowed<object> target)
    {
        var disp = (IDispatchRaw)target.Value;
        return disp.GetTypeInfo(0, 0, out var ti) < 0 ? null : Com.CreateOwner(ti, "IDispatch.GetTypeInfo");
    }
}
