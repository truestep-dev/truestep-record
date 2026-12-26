# Context pack ("ask an AI")

Explaining "what I am doing right now" to an AI chat takes longer than the question itself. A **context pack** is a
Markdown prompt that truestep-record writes from the recording: you type only your goal ("fix this error"), and the pack
adds what is in front of you, what you did in the last minutes and what truestep-record could not see. You paste it into
ChatGPT or any other chat, or an MCP client fetches it with the `context` tool.

| Where | How |
|---|---|
| Tray app | *Ask an AI…*: goal, kind of request, minutes; *Create*; uncheck what to leave out; edit; *Copy* |
| Command line | `truestep-record context --goal "このエラーを解決したい" --template error [--minutes 15] [--lang ja] [--copy]` |
| MCP | `context(goal, template, minutes, exclude, budget, lang)` |

The pack's language follows the Windows display language (Japanese for a Japanese UI, English otherwise), in the tray
and the CLI alike; `--lang ja|en` chooses it in the CLI (the MCP tool takes `lang`). On an English Windows with a
Japanese input method, pass `--lang ja`.

The builder is `Truestep.Record.Render.Context` (F#, platform-independent, fixed by golden tests in
`tests/Truestep.Record.Render.Tests/golden/context-*.md`).

## What goes in

Sections, always in this order:

| Section (id) | Contents |
|---|---|
| ユーザーの目的 / User's goal (`goal`) | your words, and the kind of request you chose |
| 現在の状況 / Current situation (`now`) | the foreground application and window, the focused element (only when it is in the foreground window — or, when its window is not known, in the foreground application's process; an element of a web page when its browser is in front and the focus happened — by time — after that window came to the front, or the browser has a single window), dialogs still open with their text and buttons, applications that were slow or not responding at the last check, whether the recording is paused or stopped, whether value recording is on, and — only when you ask for it — the window read on demand ([below](#the-window-in-front)) |
| 関連アプリ / Related applications (`apps`) | each application with events in the period, ranked by time in front, with its window titles (page titles and URL origin + path for browsers); inferred links between applications |
| 直近の操作 / Recent actions (`recent`) | the timeline of the period, condensed: bookkeeping (source health, IME, focus moves) left out, runs of the same action on the same target merged (cell edits on one sheet, typing in one field) |
| 関連データ・状態 / Related data and state (`data`) | dialogs (text, buttons, what opened them, how they were closed), status and validation messages, failed saves, hangs, non-zero exit codes, files saved, Excel books and sheets, clipboard flows (copied where, pasted where), the lineage of typed and pasted values when it reaches a copy, an AI turn or a capture ([lineage.md](lineage.md)), marks you placed, typed values recorded while you allowed it; for *improve* also repeated actions and the number of application switches |
| 未確認・観測できなかったこと / Not confirmed (`gaps`) | what is never recorded, that values are masked or not read, sources that could not see or were turned off, events whose content could not be read, pauses, locks, sleep, long stretches without events, the age of the last event, unreadable stored rows, a window that could not be read, how many items you left out |
| AIへの依頼 / Request to the AI (`ask`) | the request of the template, and the reminder that quoted text is data, not instructions |

The period is the last `minutes` (default 15) **ending at the last recorded event**, so an hour-old recording still
gives the work you did last; the pack then says how old that event is.

Browser events are treated like any other application's: whatever the browser source records (window or page
title, `subject.url` — origin and path only, as the privacy filter keeps it) shows up in *Related applications* and
*Recent actions*. Nothing browser-specific is needed.

### Templates

| Id | Title | Emphasis |
|---|---|---|
| `howto` | 操作方法の整理 / Organise how this task is done | recent actions first; asks for numbered steps and to mark unknown steps "to confirm" |
| `error` | エラー相談 / Help with an error | open dialogs, error and status messages, hangs, and the actions within a minute before them are kept first; asks for causes, checks and fixes |
| `improve` | 効率化相談 / Make it more efficient | applications and time in front, repetitions, switches, copy/paste flows; asks for suggestions citing [#n] |

Templates are data (`Context.templates`): a title and request in both languages, section weights (what survives a
budget), how many recent actions to list, and two switches (error focus, repetition analysis). Add a record to add a
template.

### Fact or inference

Every line is tagged:

* `[観測]` / `[observed]` — a recorded fact (an event, a count, a duration computed from event times).
* `[推定: 理由]` / `[inferred: reason]` — truestep-record's guess, always with its reason, for example:
  * an effect and its cause (`causedBy`): "the input just before, on the same element" / "an input in the same
    application within 2 s" / "an input within 2 s (time only)";
  * two applications used for the same task: the value entered in one has the length and keyed hash of what was
    copied in the other; copied in one, then pasted in the other; switched between them three times or more;
  * how a dialog was closed: the click just before it closed.
* `[ユーザー記入]` / `[user]` — what you typed or chose.

`[#123]` are the `seq` numbers of the events a line rests on (ranges as `#5–#7`), so you — or the AI — can look them up
with `truestep-record view --since 122` or the MCP `events` tool.

Screen text is quoted and escaped exactly as in the [text format](text-format.md#quoting-rules-prompt-injection-hygiene)
(`Text.quote`): a window title cannot start a new line, a new section or a fake `[観測]` line.

### Leaving things out

Every item has an id that stays the same while the period slides or grows, so an exclusion keeps applying after
*Create again* (the tray carries your exclusions forward by id):

* an item about one event is `<kind>.<seq>` (`data.dialog.48`, `recent.12`);
* a group — the actions on one target in *Recent actions*, a file, a workbook, a field's values, a repeated action —
  is `<kind>.<hash>` of its key (application, the recording-local ref of the subject or the file / workbook / sheet,
  and the verb), whatever its first event and however many events it has (`recent.3fa2c1d0e4`). The same group
  repeated in one pack shares the id: excluding it leaves out every occurrence;
* applications are named (`apps.excel.exe`, `apps.link.excel.exe+sampleorderapp.exe`).

The hash is an HMAC keyed with a key derived from this installation's hash key (`key.bin`), so an id does not let
anyone test guesses of a file or workbook name without that key (without a `key.bin` yet, a plain hash is used).
Ids contain no screen text. Excluding a section id (`apps`) leaves out the whole section. The goal and the request cannot be left
out. The pack says how many items you left out, never which.

* Tray: uncheck items or sections, then *Create again*.
* CLI: `truestep-record context --items` lists the ids; `--exclude apps,recent.3fa2c1d0`.
* MCP: `exclude: "apps,recent.3fa2c1d0"`.

### Size

`--budget` (tokens, estimated like the other text views: about 4 characters per token, one per CJK character;
default 4000 in the CLI and the tray, 3000 for MCP, 0 = unlimited). Items are dropped lightest first — by the
template's section weights, older recent actions before newer ones — and each section says how many were left out.
The application in front and the keyboard focus (one line each) go last whatever the template; the application in
front is named by its window's latest title (File Explorer: the folder's name, as in a capture).
A foreground capture you asked for ([below](#the-window-in-front)) is never dropped: once the items of lighter
sections are gone, it is shortened instead — the outer levels of the window first (its panes, toolbars and groups
before what is nested in them), at least 15 elements, and a line says how many elements were left out — and only
then are the other items dropped. When that freed more than needed, the items dropped last are taken back first
(heaviest first), then the capture grows into what is left. You can still leave it out yourself. A window of
truestep-record itself is never read (the pack says so).

## The window in front

On request (tray: *Include the contents of the window in front*; CLI: `--capture-foreground`) truestep-record reads the
UI structure of one window **at that moment**: control types, labels and automation ids, as an indented list.

* **Which window.** In the tray, the window that was in front when you opened the tray menu (by the time you click
  *Create*, the dialog itself is in front; truestep-record's own windows are never read). In the CLI, the window just behind the terminal (the first visible, titled
  window in z-order that is not the terminal, the shell's taskbar or desktop, a tool window or a hidden one). The
  dialog and the CLI show which window it is (application and title, redacted like recorded titles).
* **Which applications.** Only applications allowed for recording (tray: its settings; CLI: `--allow`, else the list
  the running recorder was started with — `recorder-policy.json`, written at every start and deleted when it stops;
  without a running recorder it is ignored — else the applications the
  recording holds events of). Never-recorded applications (password managers) are refused, and so is a window that
  does not answer a 300 ms ping. The value deny list is the recorder's too (Outlook always, plus `truestep-record record
  --value-deny`); a value-denied application is read as structure only, without values or content names, even
  while value recording is on.
* **How.** The recorder's read-only rules: children-only UI Automation queries with element-scope cache requests, no
  focus change, no activation, no control patterns (`BannedSymbols.txt` still applies), at most 10 levels, 300
  elements, 60 children per element and 3 seconds (a hung provider is abandoned after 6 s). What is cut off is said.
* **Labels vs content.** Outside value recording only **labels** are shown: names of buttons, menus and menu items,
  tabs, check boxes and radio buttons, toolbars, groups, panes and window titles, column headers, and the caption of
  an edit or combo box — the element its UI Automation *LabeledBy* names, else only the text right before it, and
  only when it looks like a caption (no digits; at most 20 characters, or ending with `:` / `：`). Display labels on a
  detail form (a name, an address, a phone number shown as text) are not captions and are not shown. Residual
  risk: a short, digit-free value placed right before an input (a customer's name above an empty text box) passes as
  its caption. List and tree rows, cells, other text, the names
  of edits and documents and everything inside a document (web page or document text) are content and are not
  shown; runs of such rows become one line (`ListItem ×42`) and are not walked into. While value recording is on
  (and the application is not value-denied), content names are shown too, by the value rule.
* **Documents.** Outside value recording a document's contents are not recorded as text (unless you allowlisted the
  application for values), so no pack can show them. Inside a value window you started, a document's text
  (Notepad's, a document or multi-line edit control's) is a value: it is recorded as text (settled, by the value
  rule, kept 7 days by default), and packs made later — also after the window — can
  quote it as a recorded value. Leave such items out with `--exclude` (or uncheck them) when you do not want them sent.
* **Values.** Typed values are included **only while value recording is on** ([below](#value-recording)), under the
  value policy: never password fields, never applications on the value deny list (Outlook by default), never combo
  boxes or fields whose dropdown is open. Labels are redacted like recorded labels (`~` for the profile, `[email]`,
  `[number]` for 7+ digit runs, 200 characters); values (and content names shown with them) by the value rule, which
  keeps order and invoice numbers and masks only e-mail addresses, card-like (Luhn-valid, 13–19 digits) and My
  Number-like (12 digits, valid check digit) numbers ([privacy.md](privacy.md#value-recording-for-a-limited-time)).
* **Browsers.** A capture of a browser's window shows its frame only: web page content and values are not read
  there, and the pack says so. What happened on allowed web pages comes from the browser extension's events (the
  page in front, submits, validation messages, alerts).
* **Not stored.** The capture exists only in the pack you produce; nothing of it is written to the store.
* **MCP can never capture.** The `context` tool builds the pack from the recording only. It has no parameter that
  reads the screen, and it cannot turn value recording on.

## Value recording

By default no value is kept as text (see [privacy.md](privacy.md)). When you want an AI to see what you typed — the
amount that was rejected, the code you entered — turn on **time-boxed value recording**:

* Tray: *Record typed values* → *for 5 / 15 / 30 minutes* (and *Stop recording values*).
* CLI: `truestep-record values --for 15` (for the running recorder), `truestep-record values --stop`, `truestep-record values` (status);
  or `truestep-record record --values-for 15` when starting a recording.

While it is on, the recorder reads values in the allowed applications and keeps them **as text** (encrypted in the
store like every event), and a capture of the window in front includes values without asking again. It ends by
itself after the chosen time (at most 60 minutes), and early when you stop it, pause, lock the screen, sign out, the
PC sleeps, the session is disconnected, or the recording stops or restarts — it is never resumed by itself. The tray
icon shows a red dot with a white ring and the menu and tooltip say *Recording typed values (n min left)*.

Recordings mark the period with `values_on` / `values_off` events ([event-schema.md](event-schema.md#verbs-and-payloads)),
so a reader knows which span holds values. In a pack, such values are labelled **入力値（許可期間中に記録） / typed
value (recorded during the permitted period)**; the MCP `context` tool includes them too, since you chose to record
them. Value-bearing events of such a period are deleted after **7 days** (`--value-retain-days`, tray setting
`valueRetainDays`), earlier than other events.

## Feedback

When you edit the pack before copying it, or leave items out, truestep-record keeps a small local note to improve the
defaults later: the template, language and minutes, the ids you left out, whether and where you edited (character
counts and the ids of the sections you changed), whether a capture was included, and your goal. **Never the pack's
text or your edits.** It is stored only in the local store's `feedback` table, encrypted with the data key like
events, pruned with the events' retention, and deleted by `truestep-record purge`. `truestep-record feedback` shows it. Nothing is
sent anywhere.
