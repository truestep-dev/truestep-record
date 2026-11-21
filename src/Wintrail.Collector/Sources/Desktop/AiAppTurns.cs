using System.Text.Json.Nodes;
using Wintrail.Browser;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Lineage;

namespace Wintrail.Collector.Sources.Desktop;

/// <summary>
/// AI chat turns of desktop AI apps (ChatGPT, Claude, Microsoft Copilot; shared/tool-catalog.json role ai_chat), from
/// what the input source sees (docs/lineage.md#desktop-ai-apps): a prompt is sent by Enter in the app or a click on its
/// Send button; the composer's text is read once at that moment only to classify it (shared/prompt-kinds.json) and
/// hash it (<see cref="AiHash.Prompt"/>), then dropped (kept as text only inside the value window). Images pasted into
/// the app since its previous prompt become <c>clipboard_image</c> attachments with their clipboard number. A copy in
/// the app is tied to the window's latest turn. Per window: the conversation is the window title (keyed hash), the
/// turn index counts prompts sent in this recording. Thread-safe.
/// </summary>
public sealed class AiAppTurns(RefRegistry refs, byte[]? hashKey)
{
    private sealed class Window
    {
        public string? Conversation;
        public int Turns;
        public string? LastTurn;
        public readonly List<long> ImagePastes = [];
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<long, Window> _windows = [];

    /// <summary>Send buttons of the composer, by name (lower case, without trailing punctuation).</summary>
    private static readonly HashSet<string> SendNames = ["send", "send message", "send prompt", "submit", "送信", "メッセージを送信", "送信する"];

    public static bool IsSendButton(string? name, int controlTypeId) =>
        controlTypeId == UiaIds.ButtonType && name != null && SendNames.Contains(name.Trim().TrimEnd('.', '…').ToLowerInvariant());

    private Window Of(long hwnd)
    {
        if (!_windows.TryGetValue(hwnd, out var w))
        {
            if (_windows.Count > 256) _windows.Clear();
            _windows[hwnd] = w = new Window();
        }
        return w;
    }

    /// <summary>A paste into the app's window: an image (by its clipboard number) is attached to the next prompt.</summary>
    public void Pasted(long hwnd, long clipSeq, bool image)
    {
        if (!image) return;
        lock (_lock)
        {
            var w = Of(hwnd);
            if (!w.ImagePastes.Contains(clipSeq) && w.ImagePastes.Count < 10) w.ImagePastes.Add(clipSeq);
        }
    }

    /// <summary>The <c>a…</c> ref of the window's latest turn (for a copy in the app), or null.</summary>
    public string? LastTurn(long hwnd) { lock (_lock) return _windows.TryGetValue(hwnd, out var w) ? w.LastTurn : null; }

    /// <summary>A prompt was sent in window <paramref name="hwnd"/> of <paramref name="exe"/>. <paramref name="text"/>
    /// is the composer's text read at send time (null = not readable); it is classified and hashed here and returned
    /// as text only when <paramref name="keepText"/> (the value window is on). Returns the turn subject and the
    /// <c>AiPrompt</c> payload.</summary>
    public (RawSubject subject, JsonObject payload) Prompt(string exe, long hwnd, string? title, string? text, bool keepText)
    {
        var app = Path.GetFileName(exe.Replace('\\', '/'));
        lock (_lock)
        {
            var w = Of(hwnd);
            var conv = hashKey != null && !string.IsNullOrEmpty(title) ? AiHash.Conversation(hashKey, app, title) : null;
            if (conv != w.Conversation) { w.Conversation = conv; w.Turns = 0; }
            int turn = ++w.Turns;
            var identity = $"desk|{app}|{hwnd.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{conv}|{turn}";
            var subject = new RawSubject("AiTurn") { Ref = refs.AiTurn(identity), ConversationHash = conv, TurnIndex = turn };
            w.LastTurn = subject.Ref;
            var payload = new JsonObject
            {
                ["kind"] = "AiPrompt",
                ["site"] = app,
                ["promptKind"] = PromptClassifier.Classify(text),
            };
            if (hashKey != null && !string.IsNullOrWhiteSpace(text)) payload["promptHash"] = AiHash.Prompt(hashKey, text);
            payload["promptText"] = keepText && !string.IsNullOrEmpty(text) ? new JsonObject { ["kind"] = "Text", ["text"] = text } : "NotRead";
            payload["attachments"] = new JsonArray(w.ImagePastes.Select(n => (JsonNode)new JsonObject { ["kind"] = "clipboard_image", ["clipSeq"] = n }).ToArray());
            w.ImagePastes.Clear();
            return (subject, payload);
        }
    }
}

/// <summary>
/// The composer of each desktop AI app (where a prompt is typed), so that Enter counts as sending only there and the
/// composer is the only element whose text is read. Matched by control type plus the class / automation id the app's
/// web view gives its prompt box (ChatGPT and Claude: a ProseMirror editor; ChatGPT: <c>prompt-textarea</c>; Copilot:
/// <c>userInput</c>). To be verified on Windows; an app without a known composer sends nothing.
/// </summary>
public static class AiAppAdapters
{
    private sealed record Adapter(string[] Classes, string[] AutomationIds);

    private static readonly Dictionary<string, Adapter> Adapters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ChatGPT.exe"] = new(["ProseMirror"], ["prompt-textarea"]),
        ["Claude.exe"] = new(["ProseMirror"], []),
        ["Copilot.exe"] = new([], ["userInput", "userInputTextArea"]),
        ["M365Copilot.exe"] = new([], ["userInput", "m365-chat-editor-target-element"]),
    };

    private static readonly HashSet<string> ComposerTypes = new(StringComparer.Ordinal) { "Edit", "Document", "Group", "Custom" };

    public static bool IsComposer(string? exe, string? controlType, string? automationId, string? className)
    {
        if (exe == null || controlType == null || !ComposerTypes.Contains(controlType)) return false;
        if (!Adapters.TryGetValue(Path.GetFileName(exe.Replace('\\', '/')), out var a)) return false;
        return (className != null && a.Classes.Any(c => className.Split(' ').Contains(c, StringComparer.Ordinal)))
               || (automationId != null && a.AutomationIds.Contains(automationId, StringComparer.Ordinal));
    }
}

/// <summary>
/// Enter while an IME composes (Japanese input) commits the composition, it does not send. The low-level hook sees the
/// keys the IME handles as VK_PROCESSKEY (0xE5); an Enter after such keys, before any other key, is the commit.
/// </summary>
public sealed class ImeEnterFilter
{
    public const int VK_PROCESSKEY = 0xE5;
    private bool _composing;

    /// <summary>Feeds a key-down; true when this key is an Enter that may send (not an IME commit).</summary>
    public bool SendsEnter(int vk)
    {
        switch (vk)
        {
            case VK_PROCESSKEY: _composing = true; return false;
            case KeyClassifier.VK_RETURN:
                if (_composing) { _composing = false; return false; }
                return true;
            case KeyClassifier.VK_ESCAPE: _composing = false; return false;
            default:
                // modifiers do not end a composition; any other key that is not the IME's does
                if (KeyClassifier.ModifierOf(vk) == Modifiers.None) _composing = false;
                return false;
        }
    }
}
