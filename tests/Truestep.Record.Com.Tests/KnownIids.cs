namespace Truestep.Record.Com.Tests;

/// <summary>
/// Manifest of known-correct IIDs / CLSIDs, by COM name. Every entry is cross-checked against independent oracles
/// (System.Runtime.InteropServices.ComTypes, and CsWin32 = Windows metadata) in IidManifestTests, except the Office
/// entries, which are not in Windows metadata (AppEvents is checked at runtime against Excel's own typelib instead).
/// To add a COM interface to the product: add it here AND make sure an oracle agrees, or list it in NoOracle with a reason.
/// </summary>
public static class KnownIids
{
    public static readonly IReadOnlyDictionary<string, Guid> Manifest = new Dictionary<string, Guid>
    {
        ["IUnknown"] = new("00000000-0000-0000-C000-000000000046"),
        ["IDispatch"] = new("00020400-0000-0000-C000-000000000046"),
        ["IMessageFilter"] = new("00000016-0000-0000-C000-000000000046"),
        ["IConnectionPointContainer"] = new("B196B284-BAB4-101A-B69C-00AA00341D07"),
        ["IConnectionPoint"] = new("B196B286-BAB4-101A-B69C-00AA00341D07"),
        ["IRunningObjectTable"] = new("00000010-0000-0000-C000-000000000046"),
        ["IEnumMoniker"] = new("00000102-0000-0000-C000-000000000046"),
        ["IMoniker"] = new("0000000F-0000-0000-C000-000000000046"),
        ["IBindCtx"] = new("0000000E-0000-0000-C000-000000000046"),
        ["ITypeInfo"] = new("00020401-0000-0000-C000-000000000046"),
        ["ITypeLib"] = new("00020402-0000-0000-C000-000000000046"),
        // MSAA fallback of the desktop sources (AccessibleObjectFromEvent); the UIA interop's IAccessible has the same IID
        ["IAccessible"] = new("618736E0-3C3D-11CF-810C-00AA00389B71"),
        ["Excel.AppEvents"] = new("00024413-0000-0000-C000-000000000046"),
        ["Excel.Application"] = new("00024500-0000-0000-C000-000000000046"),
    };

    /// <summary>Entries without a compile-time oracle, with the reason.</summary>
    public static readonly IReadOnlyDictionary<string, string> NoOracle = new Dictionary<string, string>
    {
        ["Excel.AppEvents"] = "Office type library is not in Windows metadata; verified at attach time (typelib GetTypeInfoOfGuid + DISPID check)",
        ["Excel.Application"] = "Office CLSID; verified at runtime by the ROT display name !{00024500-...} and GetActiveObject",
    };
}
