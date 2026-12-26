using Microsoft.Win32;

namespace Truestep.Record.Tray;

/// <summary>The per-user Run key (<c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>): values are command lines
/// started at sign-in. Behind an interface so the logic is tested without a registry.</summary>
public interface IRunKey
{
    string? Get(string name);
    void Set(string name, string command);
    void Delete(string name);
}

/// <summary>The real Run key of the current user (no administrator rights needed).</summary>
public sealed class RegistryRunKey : IRunKey
{
    public const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? Get(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        return key?.GetValue(name) as string;
    }

    public void Set(string name, string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
        key.SetValue(name, command, RegistryValueKind.String);
    }

    public void Delete(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>"Start at sign-in": the tray app registered under its own Run value, with its data directory when that is
/// not the default.</summary>
public sealed class StartupRegistration(IRunKey runKey, string exePath, string? home = null)
{
    public const string ValueName = "truestep-record";

    /// <summary>The command line written to the Run key: the quoted executable, plus <c>--home</c> when given.</summary>
    public string Command => home == null ? Quote(exePath) : $"{Quote(exePath)} --home {Quote(home)}";

    /// <summary>True when the Run value starts this executable (a value pointing at another copy counts as off, so
    /// turning it on repairs it).</summary>
    public bool IsEnabled => runKey.Get(ValueName) is { } v && string.Equals(v.Trim(), Command, StringComparison.OrdinalIgnoreCase);

    public void Enable() => runKey.Set(ValueName, Command);

    public void Disable() => runKey.Delete(ValueName);

    public void Set(bool enabled)
    {
        if (enabled) Enable();
        else Disable();
    }

    private static string Quote(string s) => "\"" + s.Trim('"') + "\"";
}
