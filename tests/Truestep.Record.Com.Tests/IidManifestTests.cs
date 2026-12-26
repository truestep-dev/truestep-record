using System.Reflection;
using System.Runtime.InteropServices;
using Truestep.Record.Com;
using Xunit;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace Truestep.Record.Com.Tests;

/// <summary>
/// Declaration mistakes (e.g. IConnectionPointContainer once declared with "-00DD010EF3AA" instead of "-00AA00341D07",
/// which made every Advise fail with E_NOINTERFACE) are caught here, before anything runs on Windows.
/// </summary>
public class IidManifestTests
{
    /// <summary>The product assemblies whose COM declarations are checked (Truestep.Record.Com and the collector).</summary>
    public static readonly Assembly[] ProductAssemblies = { typeof(Truestep.Record.Com.Com).Assembly, typeof(Truestep.Record.Collector.Pipeline.RawEvent).Assembly };

    /// <summary>
    /// Checks every [ComImport]/[Guid] interface in <paramref name="types"/> against the manifest. Returns problems.
    /// COM name: [ComContract("...")] for hand-written interfaces; the type name for CsWin32-generated ones (Windows.Win32.*).
    /// </summary>
    public static List<string> CheckInterfaces(IEnumerable<Type> types, out int checkedCount)
    {
        var problems = new List<string>();
        checkedCount = 0;
        foreach (var t in types.Where(t => t.IsInterface && (t.IsImport || t.IsDefined(typeof(GuidAttribute), false))))
        {
            checkedCount++;
            var contract = t.GetCustomAttribute<ComContractAttribute>();
            string? comName = contract?.ComName
                ?? (t.Namespace?.StartsWith("Windows.Win32", StringComparison.Ordinal) == true ? t.Name : null);
            if (comName == null)
            {
                problems.Add($"{t.FullName}: hand-written COM interface without [ComContract(\"<COM name>\")]");
                continue;
            }
            if (!KnownIids.Manifest.TryGetValue(comName, out var expected))
            {
                problems.Add($"{t.FullName}: '{comName}' is not in the IID manifest (tests/Truestep.Record.Com.Tests/KnownIids.cs)");
                continue;
            }
            if (t.GUID != expected)
                problems.Add($"{t.FullName}: [Guid] {{{t.GUID}}} != manifest {comName} {{{expected}}}");
        }
        return problems;
    }

    [Fact]
    public void EveryComInterfaceInTheProductMatchesTheManifest()
    {
        var problems = CheckInterfaces(ProductAssemblies.SelectMany(a => a.GetTypes()), out int n);
        Assert.True(n >= 2, $"expected to find the product's COM interfaces, found {n}");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>Regression test: that exact typo must be reported.</summary>
    [Fact]
    public void TheOriginalIcpcTypoIsDetected()
    {
        var problems = CheckInterfaces(new[] { typeof(BadIcpc), typeof(UnlabelledCom), typeof(UnknownCom) }, out _);
        Assert.Contains(problems, p => p.Contains(nameof(BadIcpc)) && p.Contains("00dd010ef3aa") && p.Contains("00aa00341d07"));
        Assert.Contains(problems, p => p.Contains(nameof(UnlabelledCom)) && p.Contains("without [ComContract"));
        Assert.Contains(problems, p => p.Contains(nameof(UnknownCom)) && p.Contains("not in the IID manifest"));
    }

    [Fact]
    public void ManifestAgreesWithIndependentOracles()
    {
        var comTypes = typeof(ComTypes.IConnectionPoint).Assembly.GetTypes()
            .Where(t => t.IsInterface && t.Namespace == "System.Runtime.InteropServices.ComTypes")
            .ToDictionary(t => t.Name);
        // CsWin32 runs in this test project with allowMarshaling=false (NativeMethods.json), so COM interfaces come out as
        // structs carrying `static readonly Guid IID_Guid` taken from Windows metadata (incl. IUnknown / IDispatch).
        // CsWin32 output anywhere (this assembly + the product's own generated declarations; CsWin32 skips types that a
        // referenced assembly already exposes via InternalsVisibleTo). Generated from Windows metadata either way.
        var csWin32 = ProductAssemblies.Prepend(typeof(IidManifestTests).Assembly).SelectMany(a => a.GetTypes())
            .Where(t => t.Namespace?.StartsWith("Windows.Win32", StringComparison.Ordinal) == true && !t.IsNested)
            .Select(t => (t, iid: CsWin32Iid(t)))
            .Where(x => x.iid != null)
            .GroupBy(x => x.t.Name).ToDictionary(g => g.Key, g => (type: g.First().t, iid: g.First().iid!.Value));
        var problems = new List<string>();
        var oracleCounts = new Dictionary<string, int>();
        foreach (var (name, iid) in KnownIids.Manifest)
        {
            int oracles = 0;
            if (comTypes.TryGetValue(name, out var ct))
            {
                oracles++;
                if (ct.GUID != iid) problems.Add($"{name}: manifest {{{iid}}} != ComTypes {{{ct.GUID}}}");
            }
            if (csWin32.TryGetValue(name, out var cw))
            {
                oracles++;
                if (cw.iid != iid) problems.Add($"{name}: manifest {{{iid}}} != CsWin32 {cw.type.FullName} {{{cw.iid}}}");
            }
            oracleCounts[name] = oracles;
            if (oracles == 0 && !KnownIids.NoOracle.ContainsKey(name))
                problems.Add($"{name}: no oracle (ComTypes / CsWin32) — add one or justify in KnownIids.NoOracle");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.Equal(2, oracleCounts["IConnectionPointContainer"]); // both ComTypes and CsWin32 agree on the IID that was once mistyped
        Assert.Equal(1, oracleCounts["IDispatch"]);
    }

    /// <summary>CsWin32 emits most COM interfaces as structs with IID_Guid (allowMarshaling=false), a few (e.g. IMessageFilter) as [ComImport] interfaces.</summary>
    private static Guid? CsWin32Iid(Type t)
    {
        var f = t.GetField("IID_Guid", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (f != null) return (Guid)f.GetValue(null)!;
        if (t.IsInterface && t.IsImport) return t.GUID;
        return null;
    }

    [Fact]
    public void GuidConstantsMatchTheManifest()
    {
        var map = new Dictionary<string, string>
        {
            [nameof(Iids.IID_IDispatch)] = "IDispatch",
            [nameof(Iids.IID_IConnectionPointContainer)] = "IConnectionPointContainer",
            [nameof(Iids.DIID_ExcelAppEvents)] = "Excel.AppEvents",
            [nameof(Iids.CLSID_ExcelApplication)] = "Excel.Application",
        };
        var fields = typeof(Iids).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(Guid)).ToList();
        Assert.NotEmpty(fields);
        foreach (var f in fields)
        {
            Assert.True(map.TryGetValue(f.Name, out var comName), $"Iids.{f.Name} has no manifest mapping in this test");
            Assert.Equal(KnownIids.Manifest[comName!], (Guid)f.GetValue(null)!);
        }
    }

    // ---- deliberately wrong declarations (only in the test assembly; never scanned by the product test) ----
    [ComImport, Guid("B196B284-BAB4-101A-B69C-00DD010EF3AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [ComContract("IConnectionPointContainer")]
    internal interface BadIcpc { }

    [ComImport, Guid("B196B286-BAB4-101A-B69C-00AA00341D07"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface UnlabelledCom { }

    [ComImport, Guid("12345678-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [ComContract("IFooBar")]
    internal interface UnknownCom { }
}
