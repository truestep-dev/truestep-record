using System.Globalization;

namespace Wintrail.Tray;

/// <summary>Every user-visible string of the tray app, in English and Japanese (chosen by the OS UI culture).</summary>
public sealed record TrayText
{
    public required string Language { get; init; }

    // status
    public required string Recording { get; init; }
    public required string Paused { get; init; }
    public required Func<DateTimeOffset, string> PausedUntil { get; init; }
    public required string Starting { get; init; }
    public required string NotRecordingNoConsent { get; init; }
    public required string NotRecordingBusy { get; init; }
    public required string NotRecordingFailed { get; init; }
    public required string Stopped { get; init; }
    public required Func<long, string, string> TodayLine { get; init; }   // events today, size
    public required Func<string, string> SourcesUnavailable { get; init; } // source names

    // menu
    public required string Pause { get; init; }
    public required string Resume { get; init; }
    public required string Pause15 { get; init; }
    public required string Mark { get; init; }
    public required string OpenTimeline { get; init; }
    public required string Export { get; init; }
    public required string NoRecordings { get; init; }
    public required string Settings { get; init; }
    public required string StartAtSignIn { get; init; }
    public required string PurgeAll { get; init; }
    public required string Exit { get; init; }

    // dialogs
    public required string AppTitle { get; init; }
    public required string ConsentTitle { get; init; }
    public required Func<IReadOnlyList<string>, string> ConsentBody { get; init; } // allowed apps
    public required string ConsentAgree { get; init; }
    public required string ConsentDecline { get; init; }
    public required string MarkPrompt { get; init; }
    public required string Ok { get; init; }
    public required string Cancel { get; init; }
    public required Func<string, string> AlreadyRunning { get; init; }   // data dir
    public required Func<string, string> RecorderBusy { get; init; }     // data dir
    public required string PurgeConfirm { get; init; }
    public required Func<int, string> Purged { get; init; }
    public required Func<string, string> PurgeFailed { get; init; }
    public required Func<string, string> Exported { get; init; }        // path
    public required Func<string, string> Failed { get; init; }          // message
    public required string NothingToday { get; init; }

    // settings dialog
    public required string SettingsTitle { get; init; }
    public required string SettingsAllowedApps { get; init; }
    public required string SettingsReadValues { get; init; }
    public required string SettingsValueApps { get; init; }
    public required string SettingsRetainDays { get; init; }
    public required string SettingsMaxSize { get; init; }
    public required string SettingsFolders { get; init; }
    public required string SettingsAllowedDomains { get; init; }
    public required string SettingsBrowserDialogs { get; init; }
    public required string SettingsListHint { get; init; }
    public required string SettingsRestartNow { get; init; }

    public static TrayText For(CultureInfo culture) => culture.TwoLetterISOLanguageName == "ja" ? Japanese : English;

    public static TrayText Current => For(CultureInfo.CurrentUICulture);

    /// <summary>Bytes as "12.3 MB" (invariant digits; the units read the same in both languages).</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.0} KB"),
        < 1024L * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.0} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):0.00} GB"),
    };

    private static string Hm(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    public static TrayText English { get; } = new()
    {
        Language = "en",
        Recording = "Recording",
        Paused = "Paused",
        PausedUntil = t => $"Paused until {Hm(t)}",
        Starting = "Starting…",
        NotRecordingNoConsent = "Not recording (not agreed)",
        NotRecordingBusy = "Not recording (another recorder is running)",
        NotRecordingFailed = "Not recording (error)",
        Stopped = "Stopped",
        TodayLine = (n, size) => $"Today: {n:N0} events · data {size}",
        SourcesUnavailable = s => $"Cannot see: {s}",
        Pause = "Pause",
        Resume = "Resume",
        Pause15 = "Pause for 15 min",
        Mark = "Mark…",
        OpenTimeline = "Open today's timeline",
        Export = "Export",
        NoRecordings = "(no recordings)",
        Settings = "Settings…",
        StartAtSignIn = "Start at sign-in",
        PurgeAll = "Delete all data…",
        Exit = "Exit",
        AppTitle = "wintrail",
        ConsentTitle = "wintrail — before recording starts",
        ConsentBody = apps => string.Join("\r\n", [
            "wintrail records how you work on this PC, for your own review, and keeps it on this PC only.",
            "",
            "Recorded (only in the applications listed below):",
            "  • which window, button, menu or field you used, dialogs that opened, files saved",
            "  • THAT you typed, clicked or pasted — not WHAT you typed",
            "",
            "Never recorded:",
            "  • screenshots or screen images",
            "  • keystroke contents, passwords, e-mail bodies, document or clipboard contents",
            "  • field and cell values (value reading is off; you can turn it on in Settings)",
            "  • anything from other applications, and password managers ever",
            "",
            "Applications recorded: " + (apps.Count == 0 ? "(none)" : string.Join(", ", apps)),
            "",
            "You can pause, look at, export or delete the data at any time from the tray icon.",
            "Data is encrypted on disk and deleted after the retention period. Nothing is sent anywhere.",
            "Nothing is recorded until you agree.",
        ]),
        ConsentAgree = "Agree and start recording",
        ConsentDecline = "Do not record",
        MarkPrompt = "Label for this point (e.g. \"invoice 1 done\"):",
        Ok = "OK",
        Cancel = "Cancel",
        AlreadyRunning = root => $"wintrail is already running in the notification area ({root}).",
        RecorderBusy = root => $"Another wintrail recorder (`wintrail record`) is already recording into {root}.\r\nStop it first, then start the tray app again.",
        PurgeConfirm = "Delete ALL recordings and the keys?\r\n\r\nThis cannot be undone. Exports you saved elsewhere are not deleted.",
        Purged = n => $"Deleted {n} recording(s). Recording continues with a new, empty store.",
        PurgeFailed = m => $"Could not delete the data: {m}",
        Exported = p => $"Exported to {p}",
        Failed = m => $"Failed: {m}",
        NothingToday = "Nothing recorded today yet.",
        SettingsTitle = "wintrail settings",
        SettingsAllowedApps = "Applications to record (e.g. EXCEL.EXE; * = all):",
        SettingsReadValues = "Read field / cell values (masked: type, length and a keyed hash)",
        SettingsValueApps = "Applications whose values are kept as text:",
        SettingsRetainDays = "Keep data for (days, 0 = no limit):",
        SettingsMaxSize = "Maximum size (MB, 0 = no limit):",
        SettingsFolders = "Folders for file events (one per line):",
        SettingsAllowedDomains = "Web sites the browser extension records (e.g. orders.example.com, *.intra.example):",
        SettingsBrowserDialogs = "Observe JS dialogs (alert / confirm) in those sites",
        SettingsListHint = "Separate with commas or new lines. Changes apply when recording restarts.",
        SettingsRestartNow = "Settings saved. Restart recording now to apply them?",
    };

    public static TrayText Japanese { get; } = new()
    {
        Language = "ja",
        Recording = "記録中",
        Paused = "一時停止中",
        PausedUntil = t => $"{Hm(t)} まで一時停止中",
        Starting = "開始しています…",
        NotRecordingNoConsent = "記録していません（未同意）",
        NotRecordingBusy = "記録していません（別の記録が実行中）",
        NotRecordingFailed = "記録していません（エラー）",
        Stopped = "停止",
        TodayLine = (n, size) => $"今日: {n:N0} イベント · データ {size}",
        SourcesUnavailable = s => $"取得できない情報源: {s}",
        Pause = "一時停止",
        Resume = "再開",
        Pause15 = "15 分間一時停止",
        Mark = "マークを付ける…",
        OpenTimeline = "今日のタイムラインを開く",
        Export = "エクスポート",
        NoRecordings = "（記録がありません）",
        Settings = "設定…",
        StartAtSignIn = "サインイン時に起動",
        PurgeAll = "すべてのデータを削除…",
        Exit = "終了",
        AppTitle = "wintrail",
        ConsentTitle = "wintrail — 記録を始める前に",
        ConsentBody = apps => string.Join("\r\n", [
            "wintrail は、この PC でのあなたの作業の流れを、あなた自身が振り返るために記録します。データはこの PC の中だけに保存されます。",
            "",
            "記録するもの（下に挙げたアプリの中だけ）:",
            "  • どのウィンドウ・ボタン・メニュー・入力欄を使ったか、開いたダイアログ、保存したファイル",
            "  • 入力した・クリックした・貼り付けた「という事実」（何を入力したかは記録しません）",
            "",
            "記録しないもの:",
            "  • スクリーンショットや画面の画像",
            "  • 打った文字の内容、パスワード、メール本文、文書やクリップボードの中身",
            "  • 入力欄やセルの値（値の読み取りはオフです。設定で変更できます）",
            "  • 下に挙げていないアプリの操作。パスワード管理ソフトは常に記録しません",
            "",
            "記録するアプリ: " + (apps.Count == 0 ? "（なし）" : string.Join(", ", apps)),
            "",
            "通知領域のアイコンから、いつでも一時停止・内容の確認・エクスポート・削除ができます。",
            "データはディスク上で暗号化され、保存期間を過ぎると削除されます。外部には一切送信しません。",
            "同意するまで何も記録しません。",
        ]),
        ConsentAgree = "同意して記録を開始",
        ConsentDecline = "記録しない",
        MarkPrompt = "この時点に付けるラベル（例: 「請求書1件目 完了」）:",
        Ok = "OK",
        Cancel = "キャンセル",
        AlreadyRunning = root => $"wintrail はすでに通知領域で実行中です（{root}）。",
        RecorderBusy = root => $"別の wintrail の記録（`wintrail record`）が {root} に記録中です。\r\nそちらを止めてから、もう一度起動してください。",
        PurgeConfirm = "すべての記録と鍵を削除しますか？\r\n\r\n元に戻せません。別の場所に保存したエクスポートは削除されません。",
        Purged = n => $"{n} 件の記録を削除しました。新しい空のデータで記録を続けます。",
        PurgeFailed = m => $"データを削除できませんでした: {m}",
        Exported = p => $"{p} にエクスポートしました",
        Failed = m => $"失敗しました: {m}",
        NothingToday = "今日はまだ何も記録されていません。",
        SettingsTitle = "wintrail の設定",
        SettingsAllowedApps = "記録するアプリ（例: EXCEL.EXE、* = すべて）:",
        SettingsReadValues = "入力欄・セルの値を読み取る（種類・長さ・鍵付きハッシュに伏せ字化）",
        SettingsValueApps = "値を文字のまま残すアプリ:",
        SettingsRetainDays = "保存期間（日、0 = 無制限）:",
        SettingsMaxSize = "最大サイズ（MB、0 = 無制限）:",
        SettingsFolders = "ファイル操作を記録するフォルダー（1 行に 1 つ）:",
        SettingsAllowedDomains = "ブラウザー拡張で記録する Web サイト（例: orders.example.com、*.intra.example）:",
        SettingsBrowserDialogs = "そのサイトの JS ダイアログ（alert / confirm）も記録する",
        SettingsListHint = "カンマか改行で区切ります。変更は記録の再開時に反映されます。",
        SettingsRestartNow = "設定を保存しました。今すぐ記録を再開して反映しますか？",
    };
}
