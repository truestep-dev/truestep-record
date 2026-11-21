using System.Text.Json.Nodes;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Wintrail.Schema;

namespace Wintrail.Collector.Pipeline;

/// <summary>One step below the top-level window (schema <c>PathStep</c>). <see cref="Index"/> is 1-based.</summary>
public sealed record PathStepInfo(string ControlType, string? AutomationId = null, string? Name = null, string? ClassName = null, int? Index = null)
{
    internal PathStep ToSchema() => new(ControlType, Opt(AutomationId), Opt(Name), Opt(ClassName),
        Index is { } i ? FSharpOption<int>.Some(i) : FSharpOption<int>.None);

    private static FSharpOption<string> Opt(string? s) => string.IsNullOrEmpty(s) ? FSharpOption<string>.None : FSharpOption<string>.Some(s);

    /// <summary><c>subject.path</c> of a step list (<c>ElementPath.render</c>): "/Pane[@AutomationId='form']/Edit[@Name='Customer']".</summary>
    public static string Render(IEnumerable<PathStepInfo> steps) => ElementPath.render(ListModule.OfSeq(steps.Select(s => s.ToSchema())));
}

/// <summary>What a source knows about an element ref (schema <c>ElementDescriptor</c>, before the privacy filter).</summary>
public sealed record ElementDescription(
    string? AutomationId, string? Name, string? ControlType, string? ClassName, string? FrameworkId,
    IReadOnlyList<PathStepInfo>? Path, string TopLevelExe, string? TopLevelClassName = null, string? TopLevelTitle = null);

/// <summary>Maps recording-local element refs (<c>e12</c>) to descriptors. Implemented by the sources' ref registry.</summary>
public interface IElementCatalog
{
    ElementDescription? Describe(string localRef);
}

/// <summary>
/// Builds <c>elements.json</c> (schema <c>ElementTable</c>) from the events that were actually written: only refs that
/// survived the privacy filter appear, with their first and last <c>seq</c>. Names and titles go through the same
/// redaction and length cap as event labels; executables are reduced to file names. Single-threaded (pipeline consumer).
/// </summary>
public sealed class ElementTableWriter(string recordingId, IElementCatalog catalog, PrivacyFilter privacy)
{
    private readonly Dictionary<string, (long first, long last)> _seen = [];
    private readonly List<string> _order = [];
    public int Count => _order.Count;

    /// <summary>Records the element ref of an encoded event (subject.ref starting with 'e').</summary>
    public void Observe(JsonObject encoded)
    {
        if (encoded["subject"]?["ref"] is not JsonValue rv || !rv.TryGetValue<string>(out var r) || !r.StartsWith('e')) return;
        if (encoded["seq"] is not JsonValue sv) return;
        long seq = sv.TryGetValue<long>(out var l) ? l : sv.TryGetValue<int>(out var i) ? i : 0;
        if (_seen.TryGetValue(r, out var s)) _seen[r] = (s.first, seq);
        else { _seen[r] = (seq, seq); _order.Add(r); }
    }

    public ElementTable ToTable()
    {
        var entries = new List<ElementEntry>();
        foreach (var r in _order)
        {
            var d = catalog.Describe(r);
            if (d == null) continue;
            var (first, last) = _seen[r];
            var exe = Path.GetFileName(d.TopLevelExe.Replace('\\', '/'));
            var descriptor = new ElementDescriptor(
                Opt(d.AutomationId), Opt(privacy.Text(d.Name)), Opt(d.ControlType), Opt(d.ClassName), Opt(d.FrameworkId),
                d.Path == null ? FSharpOption<FSharpList<PathStep>>.None
                    : FSharpOption<FSharpList<PathStep>>.Some(ListModule.OfSeq(d.Path.Select(p => (p with { Name = privacy.Text(p.Name) }).ToSchema()))),
                new TopLevel(exe, Opt(d.TopLevelClassName), Opt(privacy.Text(d.TopLevelTitle))));
            entries.Add(new ElementEntry(r, DurableRefModule.create(recordingId, r), descriptor, first, last));
        }
        return new ElementTable(SchemaVersion.Current, recordingId, ListModule.OfSeq(entries));
    }

    public string ToJson() => Json.serializeIndented(ToTable());

    /// <summary>Writes the table atomically (temp file + rename) so a reader never sees half a file.</summary>
    public void WriteTo(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, ToJson());
        File.Move(tmp, path, overwrite: true);
    }

    private static FSharpOption<string> Opt(string? s) => string.IsNullOrEmpty(s) ? FSharpOption<string>.None : FSharpOption<string>.Some(s);
}
