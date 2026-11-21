using System.Security.Cryptography;
using System.Text;
using Wintrail.Collector.Recording;

namespace Wintrail.Tray;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var text = TrayText.Current;
        string root;
        try { root = Path.GetFullPath(HomeArg(args) ?? RecordingStore.DefaultRoot()); }
        catch (ArgumentException ex)
        {
            MessageBox.Show(ex.Message, text.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        // One tray app per data directory and session.
        using var mutex = new Mutex(initiallyOwned: true, MutexName(root), out bool first);
        if (!first)
        {
            MessageBox.Show(text.AlreadyRunning(root), text.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        var log = new TrayLog(Path.Combine(root, "tray.log"));
        var store = new RecordingStore(root);
        var settingsStore = new TraySettingsStore(root);
        var settings = settingsStore.Load();
        if (settingsStore.LoadNote is { } note) log.Write(note);
        var startup = new StartupRegistration(new RegistryRunKey(), Environment.ProcessPath ?? Application.ExecutablePath,
            HomeArg(args) == null ? null : root);

        // Nothing is recorded until the user agreed (asked once; the answer is kept in tray-settings.json).
        if (!settings.MayRecord)
        {
            using var consent = new ConsentForm(text, settings.AllowedApps);
            bool agreed = consent.ShowDialog() == DialogResult.Yes;
            settings = settings with { Consent = agreed ? Consent.Accepted : Consent.Declined, ConsentAt = DateTimeOffset.Now };
            TrySave(settingsStore, settings, log);
            log.Write(agreed ? "consent given" : "consent declined");
            if (!agreed)
            {
                try { if (startup.IsEnabled) startup.Disable(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                return 0;
            }
        }

        if (RecorderLock.IsHeld(root))
        {
            log.Write("not started: another recorder holds the data directory");
            MessageBox.Show(text.RecorderBusy(root), text.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        using var app = new TrayApp(text, store, settingsStore, log, startup);
        Application.Run(app);
        return 0;
    }

    private static string? HomeArg(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--home") return args[i + 1];
        return null;
    }

    private static string MutexName(string root)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..16];
        return $@"Local\wintrail-tray-{hash}";
    }

    internal static void TrySave(TraySettingsStore settingsStore, TraySettings settings, TrayLog log)
    {
        try { settingsStore.Save(settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Write($"settings not saved: {ex.Message}");
        }
    }
}
