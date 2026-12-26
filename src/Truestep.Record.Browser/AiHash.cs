using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Truestep.Record.Browser;

/// <summary>
/// Keyed hashes of AI-chat facts (docs/browser.md#ai-chats): the prompt text, the conversation id and attachment file
/// names are never recorded, only an HMAC-SHA256 under a key the recorder hands out. The extension computes the same
/// hashes (browser-extension/src/ai/hash.ts) with the key from the policy; both are tested against
/// browser-extension/test/vectors/ai-hash.json, so a desktop source can compute a hash that matches the browser's.
/// <para>The key is <see cref="DeriveKey"/> of the installation's hash key: a purpose-bound sub-key, so the key that
/// travels to the browser (and lives in a renderer process) does not also produce the installation's value hashes.</para>
/// </summary>
public static partial class AiHash
{
    /// <summary>Hex length of a hash: the first 16 bytes of the HMAC.</summary>
    public const int HexLength = 32;

    /// <summary>The AI-chat key: HMAC-SHA256(installation key, "truestep-record/ai-chat/v1").</summary>
    public static byte[] DeriveKey(byte[] installationKey) =>
        HMACSHA256.HashData(installationKey, "truestep-record/ai-chat/v1"u8);

    /// <summary>HMAC-SHA256 of the UTF-8 text, first 16 bytes as lower-case hex.</summary>
    public static string Of(byte[] key, string text) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

    /// <summary>The prompt hash: of the text normalized to NFC, whitespace runs collapsed to one space, trimmed (so a
    /// prompt typed with other line breaks still matches).</summary>
    public static string Prompt(byte[] key, string text) => Of(key, NormalizePrompt(text));

    /// <summary>The conversation hash: of <c>site + "|" + id</c> (site = the reduced origin, e.g. https://chatgpt.com).</summary>
    public static string Conversation(byte[] key, string site, string id) => Of(key, site + "|" + id);

    /// <summary>The attachment name hash: of the file name (no folder), NFC.</summary>
    public static string Name(byte[] key, string fileName) => Of(key, fileName.Normalize(NormalizationForm.FormC));

    /// <summary>NFC, every run of white space (the same explicit set as the extension's: ASCII space and controls, NBSP,
    /// the Unicode space separators, line / paragraph separators, the ideographic space) as one space, trimmed.</summary>
    public static string NormalizePrompt(string text) => Whitespace().Replace(text.Normalize(NormalizationForm.FormC), " ").Trim(' ');

    /// <summary>A well-formed hash as the extension sends it (32 lower-case hex characters).</summary>
    public static bool IsHash(string? s) => s != null && HashShape().IsMatch(s);

    [GeneratedRegex("[\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex HashShape();
}
