using System.Globalization;
using System.Text.RegularExpressions;

namespace Truestep.Record.Browser;

/// <summary>
/// The web sites the user allowed (<c>--allow-domain</c>, tray settings). <c>example.com</c> is that host only;
/// <c>*.example.com</c> is <c>example.com</c> and every subdomain. Scheme and port are not part of the match. There is
/// no "all sites" entry. Hosts are compared lower-case, internationalized names in their ASCII (punycode) form.
/// </summary>
public sealed partial class DomainList
{
    private readonly List<string> _entries;

    public DomainList(IEnumerable<string> entries)
    {
        _entries = entries.Select(Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
    }

    public static readonly DomainList None = new([]);

    /// <summary>The normalized entries (what the extension receives in the policy).</summary>
    public IReadOnlyList<string> Entries => _entries;

    public bool IsEmpty => _entries.Count == 0;

    /// <summary>An entry as typed ("https://Orders.Example.com:8443/x", "*.intra.example") in canonical form
    /// ("orders.example.com", "*.intra.example"), or null when it is not a host name (or is a bare "*").</summary>
    public static string? Normalize(string? entry)
    {
        var s = entry?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(s)) return null;
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        int cut = s.IndexOfAny(['/', '?', '#']);
        if (cut >= 0) s = s[..cut];
        int at = s.LastIndexOf('@');
        if (at >= 0) s = s[(at + 1)..];
        int colon = s.LastIndexOf(':');
        if (colon >= 0 && !s.StartsWith('[')) s = s[..colon];
        s = s.TrimEnd('.');
        bool wildcard = s.StartsWith("*.", StringComparison.Ordinal);
        var host = wildcard ? s[2..] : s;
        host = Ascii(host);
        if (host == null || !HostName().IsMatch(host)) return null;
        return wildcard ? "*." + host : host;
    }

    private static string? Ascii(string host)
    {
        if (host.Length == 0) return null;
        try { return new IdnMapping().GetAscii(host); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>True when <paramref name="host"/> (a URL's host) is allowed.</summary>
    public bool Allows(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var h = Ascii(host.Trim().TrimEnd('.').ToLowerInvariant());
        if (h == null) return false;
        foreach (var e in _entries)
        {
            if (e.StartsWith("*.", StringComparison.Ordinal))
            {
                var b = e[2..];
                if (h == b || h.EndsWith("." + b, StringComparison.Ordinal)) return true;
            }
            else if (h == e) return true;
        }
        return false;
    }

    /// <summary>True when the host of <paramref name="url"/> is allowed (only http / https URLs).</summary>
    public bool AllowsUrl(string? url) => UrlReducer.Host(url) is { } h && Allows(h);

    [GeneratedRegex(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*$")]
    private static partial Regex HostName();
}
