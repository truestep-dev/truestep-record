using System.Globalization;

namespace Truestep.Record.Tray;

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
    public required string StopRecording { get; init; }
    public required string StartRecording { get; init; }

    // observation quality report (after "Stop recording")
    public required Func<int, string> QualityBalloon { get; init; }      // rows to check
    public required Func<int, string> QualityMenu { get; init; }         // rows to check

    // dialogs
    public required string AppTitle { get; init; }
    public required string ConsentTitle { get; init; }
    /// <summary>The consent text: the allowed applications, whether value reading is on in the settings, and the
    /// applications whose values are kept as text.</summary>
    public required Func<IReadOnlyList<string>, bool, IReadOnlyList<string>, string> ConsentBody { get; init; }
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
    public required string SettingsCaptureLineage { get; init; }
    public required string SettingsListHint { get; init; }
    public required string SettingsRestartNow { get; init; }

    // time-boxed value recording
    public required string ValuesMenu { get; init; }
    public required Func<int, string> ValuesFor { get; init; }          // minutes
    public required string ValuesStop { get; init; }
    public required Func<int, string> ValuesActive { get; init; }       // minutes left
    public required string ValuesStarted { get; init; }

    // context pack ("ask an AI")
    public required string AskAi { get; init; }
    public required string ContextTitle { get; init; }
    public required string ContextGoal { get; init; }
    public required string ContextTemplate { get; init; }
    public required string ContextMinutes { get; init; }
    public required string ContextCapture { get; init; }
    public required Func<string, string?, string> ContextTarget { get; init; }   // exe, title
    public required string ContextNoTarget { get; init; }
    public required string ContextValuesOn { get; init; }
    public required string ContextValuesOff { get; init; }
    public required string ContextItems { get; init; }
    public required string ContextGenerate { get; init; }
    public required string ContextRegenerate { get; init; }
    public required string ContextCopy { get; init; }
    public required string ContextCopied { get; init; }
    public required string ContextClose { get; init; }
    public required string ContextNoRecording { get; init; }
    public required Func<string, string> ContextCaptureFailed { get; init; }   // reason id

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
        StopRecording = "Stop recording",
        StartRecording = "Start recording",
        QualityBalloon = n => $"Observation quality: {n} to check. Click to open the report.",
        QualityMenu = n => $"Observation quality: {n} to check — open",
        AppTitle = "truestep-record",
        ConsentTitle = "truestep-record — before recording starts",
        ConsentBody = (apps, readValues, valueApps) => string.Join("\r\n", [
            "truestep-record records how you work on this PC, for your own review, and keeps it on this PC only.",
            "",
            "Recorded (only in the applications listed below):",
            "  • which window, button, menu or field you used, dialogs that opened, files saved",
            "  • THAT you typed, clicked or pasted — not WHAT you typed",
            "",
            "Never recorded:",
            "  • screenshots or screen images",
            "  • passwords, e-mail bodies, clipboard contents",
            "  • what you type, field and cell values, document contents — unless you turn on",
            "    value reading for an application in Settings, or start a \"Record typed values\"",
            "    period yourself: then values and document contents are recorded (as text in a",
            "    period, kept 7 days by default; card numbers, My Numbers and e-mail addresses",
            "    still masked)",
            "    Now: " + (!readValues ? "value reading is off."
                : valueApps.Count == 0 ? "value reading is on: values are recorded masked (type, length, a keyed hash)."
                : "value reading is on: values in " + string.Join(", ", valueApps) + " are recorded as text, others masked."),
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
        AlreadyRunning = root => $"truestep-record is already running in the notification area ({root}).",
        RecorderBusy = root => $"Another truestep-record recorder (`truestep-record record`) is already recording into {root}.\r\nStop it first, then start the tray app again.",
        PurgeConfirm = "Delete ALL recordings and the keys?\r\n\r\nThis cannot be undone. Exports you saved elsewhere are not deleted.",
        Purged = n => $"Deleted {n} recording(s). Recording continues with a new, empty store.",
        PurgeFailed = m => $"Could not delete the data: {m}",
        Exported = p => $"Exported to {p}",
        Failed = m => $"Failed: {m}",
        NothingToday = "Nothing recorded today yet.",
        SettingsTitle = "truestep-record settings",
        SettingsAllowedApps = "Applications to record (e.g. EXCEL.EXE; * = all):",
        SettingsReadValues = "Read field / cell values (masked: type, length and a keyed hash)",
        SettingsValueApps = "Applications whose values are kept as text:",
        SettingsRetainDays = "Keep data for (days, 0 = no limit):",
        SettingsMaxSize = "Maximum size (MB, 0 = no limit):",
        SettingsFolders = "Folders for file events (one per line):",
        SettingsAllowedDomains = "Web sites the browser extension records (e.g. orders.example.com, *.intra.example):",
        SettingsBrowserDialogs = "Observe JS dialogs (alert / confirm) in those sites",
        SettingsCaptureLineage = "Record where pasted values came from: screen captures (region and windows, never the image) and the clipboard history",
        SettingsListHint = "Separate with commas or new lines. Changes apply when recording restarts.",
        SettingsRestartNow = "Settings saved. Restart recording now to apply them?",
        ValuesMenu = "Record typed values",
        ValuesFor = m => $"for {m} minutes",
        ValuesStop = "Stop recording values",
        ValuesActive = m => $"Recording typed values ({m} min left)",
        ValuesStarted = "Typed values and document contents in the allowed applications are recorded as text until the time is up (kept 7 days by default; never passwords; card numbers, My Numbers and e-mail addresses masked). Pausing, locking the screen or stopping ends it.",
        AskAi = "Ask an AI…",
        ContextTitle = "truestep-record — ask an AI",
        ContextGoal = "What do you want to do? (e.g. \"fix this error\")",
        ContextTemplate = "Kind of request:",
        ContextMinutes = "Minutes of recent work:",
        ContextCapture = "Include the contents of the window in front",
        ContextTarget = (exe, title) => $"Window: {exe}{(title is null ? "" : $" \"{title}\"")}",
        ContextNoTarget = "Window: (none found)",
        ContextValuesOn = "Typed values are included (value recording is on).",
        ContextValuesOff = "Structure only: buttons, menus, tabs, titles and field labels — no list rows, text on the page or typed values (value recording is off).",
        ContextItems = "Included items (uncheck to leave out):",
        ContextGenerate = "Create",
        ContextRegenerate = "Create again",
        ContextCopy = "Copy",
        ContextCopied = "Copied. Paste it into your AI chat.",
        ContextClose = "Close",
        ContextNoRecording = "Nothing has been recorded yet.",
        ContextCaptureFailed = why => $"The window was not read ({why}).",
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
        StopRecording = "記録を停止",
        StartRecording = "記録を開始",
        QualityBalloon = n => $"観測品質: {n} 件の要確認。クリックでレポートを開きます。",
        QualityMenu = n => $"観測品質: {n} 件の要確認 — 開く",
        AppTitle = "truestep-record",
        ConsentTitle = "truestep-record — 記録を始める前に",
        ConsentBody = (apps, readValues, valueApps) => string.Join("\r\n", [
            "truestep-record は、この PC でのあなたの作業の流れを、あなた自身が振り返るために記録します。データはこの PC の中だけに保存されます。",
            "",
            "記録するもの（下に挙げたアプリの中だけ）:",
            "  • どのウィンドウ・ボタン・メニュー・入力欄を使ったか、開いたダイアログ、保存したファイル",
            "  • 入力した・クリックした・貼り付けた「という事実」（何を入力したかは記録しません）",
            "",
            "記録しないもの:",
            "  • スクリーンショットや画面の画像",
            "  • パスワード、メール本文、クリップボードの中身",
            "  • 打った文字の内容、入力欄やセルの値、文書の中身 —— ただし、設定でアプリの値の",
            "    読み取りをオンにしたときや、あなたが自分で始めた「入力値を記録する」の期間中は、",
            "    値と文書の中身も記録します（期間中は文字のまま、既定で 7 日間保存。",
            "    カード番号・マイナンバー・メールアドレスは伏せ字のまま）",
            "    現在の設定: " + (!readValues ? "値の読み取りはオフです。"
                : valueApps.Count == 0 ? "値の読み取りはオンです（値は伏せ字: 種類・長さ・鍵付きハッシュ）。"
                : "値の読み取りはオンです（" + string.Join(", ", valueApps) + " の値は文字のまま、ほかは伏せ字）。"),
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
        AlreadyRunning = root => $"truestep-record はすでに通知領域で実行中です（{root}）。",
        RecorderBusy = root => $"別の truestep-record の記録（`truestep-record record`）が {root} に記録中です。\r\nそちらを止めてから、もう一度起動してください。",
        PurgeConfirm = "すべての記録と鍵を削除しますか？\r\n\r\n元に戻せません。別の場所に保存したエクスポートは削除されません。",
        Purged = n => $"{n} 件の記録を削除しました。新しい空のデータで記録を続けます。",
        PurgeFailed = m => $"データを削除できませんでした: {m}",
        Exported = p => $"{p} にエクスポートしました",
        Failed = m => $"失敗しました: {m}",
        NothingToday = "今日はまだ何も記録されていません。",
        SettingsTitle = "truestep-record の設定",
        SettingsAllowedApps = "記録するアプリ（例: EXCEL.EXE、* = すべて）:",
        SettingsReadValues = "入力欄・セルの値を読み取る（種類・長さ・鍵付きハッシュに伏せ字化）",
        SettingsValueApps = "値を文字のまま残すアプリ:",
        SettingsRetainDays = "保存期間（日、0 = 無制限）:",
        SettingsMaxSize = "最大サイズ（MB、0 = 無制限）:",
        SettingsFolders = "ファイル操作を記録するフォルダー（1 行に 1 つ）:",
        SettingsAllowedDomains = "ブラウザー拡張で記録する Web サイト（例: orders.example.com、*.intra.example）:",
        SettingsBrowserDialogs = "そのサイトの JS ダイアログ（alert / confirm）も記録する",
        SettingsCaptureLineage = "貼り付けた値の出どころを記録する：画面キャプチャ（範囲と下のウィンドウ。画像は記録しない）とクリップボード履歴",
        SettingsListHint = "カンマか改行で区切ります。変更は記録の再開時に反映されます。",
        SettingsRestartNow = "設定を保存しました。今すぐ記録を再開して反映しますか？",
        ValuesMenu = "入力値を記録する",
        ValuesFor = m => $"{m} 分間",
        ValuesStop = "入力値の記録を止める",
        ValuesActive = m => $"入力値を記録中（残り {m} 分）",
        ValuesStarted = "時間が来るまで、記録するアプリで入力した値と文書の中身を文字のまま記録します（既定で 7 日間保存。パスワードは記録せず、カード番号・マイナンバー・メールアドレスは伏せ字）。一時停止・画面ロック・記録の停止でも終わります。",
        AskAi = "AIに相談…",
        ContextTitle = "truestep-record — AIに相談",
        ContextGoal = "何をしたいですか？（例:「このエラーを解決したい」）",
        ContextTemplate = "相談の種類:",
        ContextMinutes = "含める直近の時間（分）:",
        ContextCapture = "前面ウィンドウの内容を含める",
        ContextTarget = (exe, title) => $"対象のウィンドウ: {exe}{(title is null ? "" : $"「{title}」")}",
        ContextNoTarget = "対象のウィンドウ: （見つかりません）",
        ContextValuesOn = "入力値の記録中のため、入力値も含まれます。",
        ContextValuesOff = "構造のみ（ボタン・メニュー・タブ・見出し・入力欄の名前）。一覧の行、画面の文章、入力値は含まれません（入力値の記録はオフ）。",
        ContextItems = "含める項目（チェックを外すと除外）:",
        ContextGenerate = "作成",
        ContextRegenerate = "作り直す",
        ContextCopy = "コピー",
        ContextCopied = "コピーしました。AI のチャットに貼り付けてください。",
        ContextClose = "閉じる",
        ContextNoRecording = "まだ何も記録されていません。",
        ContextCaptureFailed = why => $"ウィンドウの内容は読み取りませんでした（{why}）。",
    };
}
