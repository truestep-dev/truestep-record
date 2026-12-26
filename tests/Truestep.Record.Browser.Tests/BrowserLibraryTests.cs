using System.IO.Pipes;
using System.Text.Json.Nodes;
using Xunit;

namespace Truestep.Record.Browser.Tests;

internal static class Repo
{
    public static string Root { get; } = Find();

    private static string Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "global.json"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    public static string At(string relative) => Path.Combine(Root, relative);
}

public class FramingTests
{
    [Fact]
    public async Task MessagesRoundTripWithALittleEndianLength()
    {
        var ms = new MemoryStream();
        await Framing.WriteAsync(ms, new JsonObject { ["type"] = "x", ["text"] = "請求書発行" });
        var bytes = ms.ToArray();
        Assert.Equal(bytes.Length - 4, BitConverter.ToInt32(bytes, 0)); // little-endian on every supported platform
        ms.Position = 0;
        var m = await Framing.ReadAsync(ms);
        Assert.Equal("請求書発行", m!["text"]!.GetValue<string>());
        Assert.Null(await Framing.ReadAsync(ms)); // clean end
    }

    [Theory]
    [InlineData(new byte[] { 1, 0 })]                          // truncated header
    [InlineData(new byte[] { 10, 0, 0, 0, (byte)'{' })]        // truncated body
    [InlineData(new byte[] { 0, 0, 0, 0 })]                    // zero length
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F })]        // too large
    [InlineData(new byte[] { 2, 0, 0, 0, (byte)'[', (byte)']' })] // not an object
    [InlineData(new byte[] { 2, 0, 0, 0, (byte)'{', (byte)'x' })] // not JSON
    public async Task MalformedFramesAreRejected(byte[] data)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Framing.ReadAsync(new MemoryStream(data)));
    }

    [Fact]
    public async Task OversizedMessagesAreNotWritten()
    {
        var big = new JsonObject { ["s"] = new string('x', Framing.MaxMessageBytes) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Framing.WriteAsync(new MemoryStream(), big));
    }
}

public class DomainListTests
{
    [Theory]
    [InlineData("orders.example.com", "orders.example.com")]
    [InlineData("  https://Orders.Example.com:8443/path?q=1 ", "orders.example.com")]
    [InlineData("*.Intra.Example", "*.intra.example")]
    [InlineData("localhost", "localhost")]
    [InlineData("受注.example", "xn--uor469c.example")]
    [InlineData("*", null)]
    [InlineData("*.", null)]
    [InlineData("", null)]
    [InlineData("bad host", null)]
    [InlineData("a..b", null)]
    public void EntriesAreNormalized(string entry, string? expected) => Assert.Equal(expected, DomainList.Normalize(entry));

    [Fact]
    public void ExactHostsAndWildcards()
    {
        var d = new DomainList(["orders.example.com", "*.intra.example", "nonsense entry"]);
        Assert.Equal(["orders.example.com", "*.intra.example"], d.Entries);
        Assert.True(d.Allows("orders.example.com"));
        Assert.True(d.Allows("ORDERS.example.com."));
        Assert.False(d.Allows("www.orders.example.com"));   // exact host only
        Assert.False(d.Allows("example.com"));
        Assert.True(d.Allows("intra.example"));
        Assert.True(d.Allows("a.b.intra.example"));
        Assert.False(d.Allows("evilintra.example"));         // not a subdomain
        Assert.True(d.AllowsUrl("http://x.intra.example:8080/a?b"));
        Assert.False(d.AllowsUrl("file:///intra.example/a"));
        Assert.False(DomainList.None.Allows("orders.example.com"));
    }
}

public class UrlReducerTests
{
    // ---- URLs inside labels: the generated corpus the extension checks too (test/gen-label-fuzz.ts) ----

    [Fact]
    public void LabelFuzzCorpusGivesTheExtensionsOutputsIdempotentlyAndFast()
    {
        var corpus = JsonNode.Parse(File.ReadAllText(Repo.At("browser-extension/test/vectors/label-fuzz.json")))!.AsArray();
        Assert.True(corpus.Count >= 1000);
        UrlReducer.ReduceUrlsIn("https://warm.example/a?b=c"); // JIT and regex warm-up
        foreach (var v in corpus)
        {
            var input = v!["in"]!.GetValue<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var once = UrlReducer.ReduceUrlsIn(input);
            Assert.True(sw.ElapsedMilliseconds < 50, $"slow: {input}");
            Assert.Equal(v["out"]!.GetValue<string>(), once);
            Assert.Equal(once, UrlReducer.ReduceUrlsIn(once));
        }
    }

    [Fact]
    public void LongLabelsAreCutBeforeTheScanAndStayFast()
    {
        var unit = "https://x.example/a b?token=SECRET " + string.Concat(Enumerable.Repeat("@a.b:", 20)) + "\U00020BB7 ";
        var text = string.Concat(Enumerable.Repeat(unit, 800));
        var longLabel = text[..80_000];
        UrlReducer.ReduceUrlsIn(longLabel); // warm-up
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = UrlReducer.ReduceUrlsIn(longLabel);
        Assert.True(sw.ElapsedMilliseconds < 50, $"{sw.ElapsedMilliseconds} ms");
        Assert.True(r.Length <= UrlReducer.MaxLabelScan);
        Assert.DoesNotContain("SECRET", r);
        // never cut inside a surrogate pair
        Assert.Equal(new string('a', 511), UrlReducer.ReduceUrlsIn(new string('a', 511) + "\U00020BB7" + "/x?t=1"));
    }

    [Theory]
    [InlineData("https://​")]
    [InlineData("https://́x.example/")]
    [InlineData("Go to https://́x.example/ now")]
    [InlineData("https://a­.com/x")]
    [InlineData("https://⁠example.com/")]
    [InlineData("\U00020BB7野家.menu/x")]
    public void NothingAPageControlsThrows(string input)
    {
        _ = UrlReducer.ReduceUrlsIn(input);
        _ = UrlReducer.Reduce(input);     // the page URL rule too (Uri.IdnHost throws for some of these)
        _ = UrlReducer.Host(input);
    }

    public static IEnumerable<object?[]> Vectors() =>
        JsonNode.Parse(File.ReadAllText(Repo.At("browser-extension/test/vectors/url.json")))!.AsArray()
            .Select(v => new object?[] { v!["in"]!.GetValue<string>(), v["out"]?.GetValue<string>() });

    [Theory]
    [MemberData(nameof(Vectors))]
    public void SharedVectors(string input, string? expected) => Assert.Equal(expected, UrlReducer.Reduce(input));

    [Fact]
    public void RouteWordsAreTheSameInTheExtension()
    {
        var ts = File.ReadAllText(Repo.At("browser-extension/src/url.ts"));
        var block = ts[ts.IndexOf("export const ROUTE_WORDS", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("]);", StringComparison.Ordinal)];
        var words = System.Text.RegularExpressions.Regex.Matches(block, "'([a-z]+)'").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(UrlReducer.RouteWords.Order(), words.Order());
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void ReducingIsIdempotent(string input, string? _)
    {
        if (UrlReducer.Reduce(input) is { } once) Assert.Equal(once, UrlReducer.Reduce(once));
    }
}

public class DomIdTests
{
    public static IEnumerable<object[]> Cases() =>
        JsonNode.Parse(File.ReadAllText(Repo.At("browser-extension/test/vectors/ids.json")))!.AsArray()
            .Select(v => new object[] { v!["id"]!.GetValue<string>(), v["stable"]!.GetValue<bool>() });

    [Theory]
    [MemberData(nameof(Cases))]
    public void SharedCases(string id, bool stable) => Assert.Equal(stable, DomIds.Stable(id) != null);

    [Fact]
    public void ChromiumBrowsers() => Assert.True(DomIds.IsChromium("MSEDGE.EXE") && DomIds.IsChromium("chrome.exe") && !DomIds.IsChromium("notepad.exe"));
}

public class PolicyTests
{
    [Fact]
    public void PolicyRoundTripsAndNormalizesDomains()
    {
        var until = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        var p = new BrowserPolicy { Recorder = true, Domains = ["a.example"], Values = true, ValuesUntil = until, Dialogs = true };
        var back = BrowserPolicy.FromJson(p.ToJson())!;
        Assert.True(p.SameAs(back));
        Assert.Equal(1_800_000_000_000, p.ToJson()["valuesUntil"]!.GetValue<long>());

        var hostile = new JsonObject { ["type"] = "policy", ["recorder"] = true, ["domains"] = new JsonArray("*", "ok.example", 5), ["values"] = true, ["extra"] = "click()" };
        var q = BrowserPolicy.FromJson(hostile)!;
        Assert.Equal(["ok.example"], q.Domains);
        Assert.False(q.Values); // no end time, no values
        Assert.Null(q.ToJson()["extra"]);
        Assert.Null(BrowserPolicy.FromJson(new JsonObject { ["type"] = "events" }));
    }

    [Fact]
    public void OffObservesNothing()
    {
        var off = BrowserPolicy.Off.ToJson();
        Assert.False(off["recorder"]!.GetValue<bool>());
        Assert.Empty(off["domains"]!.AsArray());
        Assert.False(off["values"]!.GetValue<bool>());
    }
}

public class HostInstallTests
{
    private sealed class FakeRegistry : IHostRegistry
    {
        public Dictionary<string, string> Keys { get; } = [];
        public string? Get(string subKey) => Keys.GetValueOrDefault(subKey);
        public void Set(string subKey, string manifestPath) => Keys[subKey] = manifestPath;
        public void Delete(string subKey) => Keys.Remove(subKey);
    }

    [Fact]
    public void DevKeyGivesTheDocumentedIdAndMatchesTheExtensionManifest()
    {
        Assert.Equal(HostInstall.DevExtensionId, HostInstall.ExtensionIdOf(HostInstall.DevPublicKey));
        var manifest = JsonNode.Parse(File.ReadAllText(Repo.At("browser-extension/manifest.json")))!;
        Assert.Equal(HostInstall.DevPublicKey, manifest["key"]!.GetValue<string>());
        Assert.Contains(HostInstall.DevExtensionId, File.ReadAllText(Repo.At("docs/browser.md")));
    }

    [Fact]
    public void InstallRegistersBothBrowsersAndUninstallRemovesEverything()
    {
        var dir = Path.Combine(Path.GetTempPath(), "truestep-record-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var reg = new FakeRegistry();
            var host = Path.Combine(dir, "truestep-record-browser-host.exe");
            var path = HostInstall.Install(reg, dir, host, [HostInstall.DevExtensionId, HostInstall.DevExtensionId]);
            Assert.Equal(2, reg.Keys.Count);
            Assert.All(reg.Keys.Values, v => Assert.Equal(path, v));
            Assert.Contains(@"Software\Microsoft\Edge\NativeMessagingHosts\com.truestep.record.browser", reg.Keys.Keys);
            Assert.Contains(@"Software\Google\Chrome\NativeMessagingHosts\com.truestep.record.browser", reg.Keys.Keys);
            var m = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.Equal("com.truestep.record.browser", m["name"]!.GetValue<string>());
            Assert.Equal("stdio", m["type"]!.GetValue<string>());
            Assert.Equal(host, m["path"]!.GetValue<string>());
            Assert.Equal([$"chrome-extension://{HostInstall.DevExtensionId}/"], m["allowed_origins"]!.AsArray().Select(x => x!.GetValue<string>()));
            Assert.All(HostInstall.Status(reg), l => Assert.Contains(path, l));

            // what the host and the recorder read back
            var installed = HostInstall.ReadManifest(path)!;
            Assert.Equal(host, installed.HostPath);
            Assert.Equal([HostInstall.DevExtensionId], installed.ExtensionIds);
            Assert.Equal([HostInstall.DevExtensionId], HostInstall.RegisteredExtensionIds(reg));
            Assert.True(HostInstall.IsSameFile(host, installed.HostPath));
            Assert.False(HostInstall.IsSameFile(Path.Combine(dir, "other.exe"), installed.HostPath));
            Assert.False(HostInstall.IsSameFile(null, installed.HostPath));
            Assert.Null(HostInstall.ReadManifest(Path.Combine(dir, "missing.json")));
            Assert.Null(HostInstall.ExtensionIdOfOrigin("https://evil.example/"));
            Assert.Null(HostInstall.ExtensionIdOfOrigin("chrome-extension://short/"));

            // the registry's manifest wins over the data directory's; without registry entries the data directory's is used
            var dataDir = Path.Combine(dir, "data");
            var local = HostInstall.Install(new FakeRegistry(), HostInstall.ManifestDirFor(dataDir), Path.Combine(dir, "local-host.exe"), [HostInstall.DevExtensionId]);
            Assert.Equal(path, HostInstall.FindInstalled(reg, dataDir)!.ManifestPath);
            Assert.Equal(local, HostInstall.FindInstalled(new FakeRegistry(), dataDir)!.ManifestPath);
            Assert.Equal(local, HostInstall.FindInstalled(null, dataDir)!.ManifestPath);
            Assert.Null(HostInstall.FindInstalled(null, Path.Combine(dir, "nowhere")));

            // Chrome and Edge pointing at different manifests: the union, as the host accepts either
            const string storeId = "abcdefghijklmnopabcdefghijklmnop";
            var split = new FakeRegistry();
            var chromeManifest = HostInstall.Install(new FakeRegistry(), Path.Combine(dir, "chrome"), Path.Combine(dir, "chrome-host.exe"), [storeId]);
            split.Set(HostInstall.RegistryKeys[0].SubKey, chromeManifest);
            split.Set(HostInstall.RegistryKeys[1].SubKey, path);
            var union = HostInstall.FindInstalled(split, dataDir)!;
            Assert.Equal([HostInstall.DevExtensionId, storeId], union.ExtensionIds);
            Assert.Equal([host, Path.Combine(dir, "chrome-host.exe")], union.HostPaths);
            Assert.Equal(HostInstall.RegisteredExtensionIds(split).Order(), union.ExtensionIds.Order());

            HostInstall.Uninstall(reg, dir);
            Assert.Empty(HostInstall.RegisteredExtensionIds(reg));
            Assert.Empty(reg.Keys);
            Assert.False(File.Exists(path));
            Assert.All(HostInstall.Status(reg), l => Assert.EndsWith("not installed", l));

            Assert.Throws<ArgumentException>(() => HostInstall.Install(reg, dir, host, ["not-an-id"]));
            Assert.Throws<ArgumentException>(() => HostInstall.Install(reg, dir, "relative.exe", [HostInstall.DevExtensionId]));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

/// <summary>The host relay with the browser on anonymous pipes and the recorder on a real named pipe (a Unix domain
/// socket on Linux, created with CurrentUserOnly like on Windows).</summary>
public sealed class HostRelayTests : IAsyncDisposable
{
    private readonly AnonymousPipeServerStream _browserWrites = new(PipeDirection.Out);
    private readonly AnonymousPipeServerStream _browserReads = new(PipeDirection.In);
    private readonly AnonymousPipeClientStream _hostIn, _hostOut;
    private readonly string _pipe = "truestep-record-test-" + Guid.NewGuid().ToString("N")[..12];

    public HostRelayTests()
    {
        _hostIn = new AnonymousPipeClientStream(PipeDirection.In, _browserWrites.ClientSafePipeHandle);
        _hostOut = new AnonymousPipeClientStream(PipeDirection.Out, _browserReads.ClientSafePipeHandle);
    }

    private HostRelay Relay() => new(_hostIn, _hostOut, ct => BrowserPipe.TryConnectAsync(_pipe, TimeSpan.FromMilliseconds(200), ct),
        new HostIdentity("msedge.exe", 4242, HostInstall.DevExtensionId))
    {
        RetryInterval = TimeSpan.FromMilliseconds(100),
        HelloWait = TimeSpan.FromMilliseconds(500),
    };

    private static Task<JsonObject?> Read(Stream s) => Framing.ReadAsync(s).WaitAsync(TimeSpan.FromSeconds(10));

    private async Task<JsonObject> ReadBrowserUntil(Func<JsonObject, bool> match)
    {
        while (true)
        {
            var m = await Read(_browserReads) ?? throw new EndOfStreamException();
            if (match(m)) return m;
        }
    }

    private static JsonObject Events(int n) => new()
    {
        ["type"] = "events",
        ["events"] = new JsonArray(Enumerable.Range(0, n).Select(i => (JsonNode?)new JsonObject { ["verb"] = "click", ["i"] = i }).ToArray()),
    };

    [Fact]
    public async Task WithoutARecorderEventsAreDroppedAndTheExtensionObservesNothing()
    {
        var relay = Relay();
        var run = relay.RunAsync(CancellationToken.None);
        var policy = await ReadBrowserUntil(m => Framing.TypeOf(m) == "policy");
        Assert.False(policy["recorder"]!.GetValue<bool>());
        await Framing.WriteAsync(_browserWrites, new JsonObject { ["type"] = "hello", ["version"] = "0.1", ["browser"] = "msedge.exe" });
        await Framing.WriteAsync(_browserWrites, Events(3));
        var status = await ReadBrowserUntil(m => Framing.TypeOf(m) == "status" && m["dropped"]!.GetValue<long>() > 0);
        Assert.Equal(3, status["dropped"]!.GetValue<long>());
        Assert.False(status["recorder"]!.GetValue<bool>());
        _browserWrites.Dispose(); // the browser closes the port: the host ends
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, relay.Dropped);
    }

    [Fact]
    public async Task RelaysEventsToTheRecorderAndOnlyARebuiltPolicyBack()
    {
        await using var server = BrowserPipe.CreateServer(_pipe);
        var accept = server.WaitForConnectionAsync();
        var relay = Relay();
        var run = relay.RunAsync(CancellationToken.None);
        await Framing.WriteAsync(_browserWrites, new JsonObject { ["type"] = "hello", ["version"] = "0.1", ["browser"] = "msedge.exe" });
        await accept.WaitAsync(TimeSpan.FromSeconds(10));

        var hello = await Read(server);
        Assert.Equal("hello", Framing.TypeOf(hello!));
        Assert.Equal("msedge.exe", hello!["browser"]!.GetValue<string>());
        Assert.Equal(4242, hello["pid"]!.GetValue<int>());
        Assert.Equal("0.1", hello["extensionVersion"]!.GetValue<string>());

        await Framing.WriteAsync(server, new JsonObject { ["type"] = "policy", ["recorder"] = true, ["domains"] = new JsonArray("a.example"), ["act"] = "click" });
        await Framing.WriteAsync(server, new JsonObject { ["type"] = "command", ["do"] = "navigate" }); // never relayed
        var policy = await ReadBrowserUntil(m => Framing.TypeOf(m) == "policy" && m["recorder"]!.GetValue<bool>());
        Assert.Equal(["a.example"], policy["domains"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Null(policy["act"]);

        await Framing.WriteAsync(_browserWrites, Events(HostRelay.MaxEventsPerBatch + 5));
        var batch = await Read(server);
        Assert.Equal("events", Framing.TypeOf(batch!));
        Assert.Equal(HostRelay.MaxEventsPerBatch, batch!["events"]!.AsArray().Count);

        _browserWrites.Dispose();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(5, relay.Dropped);
        Assert.Null(await Read(server)); // the host closed the pipe
    }

    [Fact]
    public async Task OversizedBatchesAreSplitAndAnOversizedEventIsDroppedNeverACrash()
    {
        await using var server = BrowserPipe.CreateServer(_pipe);
        var accept = server.WaitForConnectionAsync();
        var relay = new HostRelay(_hostIn, _hostOut, ct => BrowserPipe.TryConnectAsync(_pipe, TimeSpan.FromMilliseconds(200), ct),
            new HostIdentity("msedge.exe", 4242, HostInstall.DevExtensionId))
        { RetryInterval = TimeSpan.FromMilliseconds(100), HelloWait = TimeSpan.FromMilliseconds(500), MaxOutgoingBytes = 2_000 };
        var run = relay.RunAsync(CancellationToken.None);
        await Framing.WriteAsync(_browserWrites, new JsonObject { ["type"] = "hello" });
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        await Read(server); // hello
        // the relay counts the recorder as connected only after its hello is written (then tells the browser):
        // events sent before that are dropped, so wait for it instead of racing it
        await ReadBrowserUntil(m => Framing.TypeOf(m) == "status" && m["recorder"]!.GetValue<bool>());
        JsonObject Ev(int i, int size) => new() { ["verb"] = "click", ["i"] = i, ["title"] = new string('請', size) };
        // each of 0..2 fits (~0.8 KB as UTF-8), together they do not; 3 alone is too large; 4 is small
        await Framing.WriteAsync(_browserWrites, new JsonObject { ["type"] = "events", ["events"] = new JsonArray(Ev(0, 250), Ev(1, 250), Ev(2, 250), Ev(3, 1_000), Ev(4, 1)) });
        var got = new List<int>();
        while (got.Count < 4)
        {
            var m = await Read(server);
            Assert.True(Framing.Encode(m!).Length <= 2_000);
            got.AddRange(m!["events"]!.AsArray().Select(e => e!["i"]!.GetValue<int>()));
        }
        Assert.Equal([0, 1, 2, 4], got);
        _browserWrites.Dispose();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, relay.Dropped);
        Assert.Equal(4, relay.Relayed);
    }

    [Fact]
    public void NonAsciiIsWrittenAsUtf8NotEscaped()
    {
        var body = Framing.Encode(new JsonObject { ["t"] = "請求書" });
        Assert.Equal("{\"t\":\"請求書\"}", System.Text.Encoding.UTF8.GetString(body));
    }

    [Fact]
    public async Task WhenTheRecorderGoesAwayTheExtensionIsToldToStop()
    {
        var server = BrowserPipe.CreateServer(_pipe);
        var accept = server.WaitForConnectionAsync();
        var relay = Relay();
        var run = relay.RunAsync(CancellationToken.None);
        await Framing.WriteAsync(_browserWrites, new JsonObject { ["type"] = "hello" });
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        await Read(server);
        await Framing.WriteAsync(server, new BrowserPolicy { Recorder = true, Domains = ["a.example"] }.ToJson());
        await ReadBrowserUntil(m => Framing.TypeOf(m) == "policy" && m["recorder"]!.GetValue<bool>());
        await server.DisposeAsync(); // recorder stops
        var off = await ReadBrowserUntil(m => Framing.TypeOf(m) == "policy");
        Assert.False(off["recorder"]!.GetValue<bool>());
        Assert.Empty(off["domains"]!.AsArray());
        _browserWrites.Dispose();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async ValueTask DisposeAsync()
    {
        await _hostIn.DisposeAsync();
        await _hostOut.DisposeAsync();
        await _browserWrites.DisposeAsync();
        await _browserReads.DisposeAsync();
    }
}

public class AiHashTests
{
    private static readonly JsonObject Vectors = JsonNode.Parse(File.ReadAllText(Repo.At("browser-extension/test/vectors/ai-hash.json")))!.AsObject();

    [Fact]
    public void TheSharedVectorsMatchTheExtension()
    {
        var install = Convert.FromBase64String(Vectors["installationKey"]!.GetValue<string>());
        var key = AiHash.DeriveKey(install);
        Assert.Equal(Vectors["key"]!.GetValue<string>(), Convert.ToBase64String(key));
        foreach (var c in Vectors["cases"]!.AsArray().OfType<JsonObject>())
        {
            string S(string k) => c[k]!.GetValue<string>();
            var h = S("fn") switch
            {
                "prompt" => AiHash.Prompt(key, S("text")),
                "conversation" => AiHash.Conversation(key, S("site"), S("id")),
                "name" => AiHash.Name(key, S("name")),
                _ => throw new InvalidOperationException(S("fn")),
            };
            Assert.Equal(S("hash"), h);
            Assert.True(AiHash.IsHash(h));
        }
    }

    [Fact]
    public void OnlyTheKeyedShapeCountsAsAHash()
    {
        Assert.False(AiHash.IsHash(null));
        Assert.False(AiHash.IsHash("hmac:0123456789abcdef"));
        Assert.False(AiHash.IsHash("0123456789ABCDEF0123456789ABCDEF"));
        Assert.True(AiHash.IsHash("0123456789abcdef0123456789abcdef"));
        // the browser's key is a sub-key: it never reproduces the installation's value hashes
        var install = new byte[32];
        Assert.NotEqual(install, AiHash.DeriveKey(install));
    }

    [Fact]
    public void ThePolicyCarriesTheKeyAsBase64AndDropsMalformedOnes()
    {
        var key = AiHash.DeriveKey(new byte[32]);
        var p = new BrowserPolicy { Recorder = true, Domains = ["chatgpt.com"], HashKey = key };
        var json = p.ToJson();
        Assert.Equal(Convert.ToBase64String(key), json["hashKey"]!.GetValue<string>());
        var back = BrowserPolicy.FromJson(json)!;
        Assert.Equal(key, back.HashKey);
        Assert.True(back.SameAs(p));
        Assert.False(back.SameAs(p with { HashKey = null }));
        Assert.Null(new BrowserPolicy().ToJson()["hashKey"]);
        foreach (var bad in new JsonNode?[] { "c2hvcnQ=", "not base64!", 42, new string('A', 200) })
        {
            var j = p.ToJson();
            j["hashKey"] = bad?.DeepClone();
            Assert.Null(BrowserPolicy.FromJson(j)!.HashKey);
        }
    }

    [Fact]
    public void TheHostRelaysOnlyWellFormedAdapterHealth()
    {
        var ai = HostRelay.AiHealth(new JsonObject { ["chatgpt.com"] = "unrecognised", ["claude.ai"] = "ok", ["x y"] = "ok", ["gemini.google.com"] = "rm -rf", ["*.evil"] = "ok" })!;
        Assert.Equal(2, ai.Count);
        Assert.Equal("unrecognised", ai["chatgpt.com"]!.GetValue<string>());
        Assert.Null(HostRelay.AiHealth(new JsonArray()));
        Assert.Null(HostRelay.AiHealth(new JsonObject { ["a.example"] = 3 }));
    }
}
