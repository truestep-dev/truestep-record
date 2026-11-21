using System.Text.Json.Nodes;
using Json.Schema;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>A [Fact] that only runs on Windows (skipped elsewhere, e.g. on Linux CI).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "requires Windows";
    }
}

internal static class Repo
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "global.json"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    private static readonly Lazy<JsonSchema> EventSchema = new(() =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(Root, "schema", "wintrail-event.schema.json"))));

    private static readonly Lock SchemaLock = new();

    public static IReadOnlyList<string> SchemaErrors(JsonNode node)
    {
        // re-parse: values created from CLR objects (e.g. DateTimeOffset) are only typed once written as JSON
        // one evaluation at a time: concurrent first evaluations of the shared schema (tests run in parallel) were seen to
        // report spurious oneOf failures
        EvaluationResults r;
        lock (SchemaLock)
            r = EventSchema.Value.Evaluate(JsonNode.Parse(node.ToJsonString()), new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });
        if (r.IsValid) return [];
        return r.Details.Where(d => d.Errors != null)
            .SelectMany(d => d.Errors!.Select(kv => $"{d.InstanceLocation}: {kv.Key}: {kv.Value}")).DefaultIfEmpty("invalid").ToList();
    }
}
