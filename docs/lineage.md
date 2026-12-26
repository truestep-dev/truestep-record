# Lineage: where a value came from

"Where did the value in Excel 請求一覧!B3 come from?" — truestep-record answers this from the recording, without reading the
value, the clipboard text or any file:

```text
$ truestep-record lineage --excel "請求書管理!請求一覧!B3" --lang en
14:03 "請求一覧"!$B$3 ("請求書管理.xlsx") ← 14:03 pasted ← copied from chatgpt.com Button "コピーする" ← AI answer in chatgpt.com, turn 3 ← prompt (OCR) ← pasted image ← 14:00 screen capture of OrderApp.exe "受注入力 - 受注管理"

#16 14:03:11 value written to "請求一覧"!$B$3 ("請求書管理.xlsx") in EXCEL.EXE (string, 12 chars, masked)
  ← [certain: pasted into this range (the selection)] #15 14:03:11 pasted into "請求一覧"!$B$3 ("請求書管理.xlsx") in EXCEL.EXE (Ctrl+V)
    ← [certain: same clipboard sequence number clip#125] #13 14:01:02 clipboard (text, 12 chars, msedge.exe) clip#125
      ← [certain: the first clipboard change after the copy, same application] #12 14:01:02 copied (command) in chatgpt.com: Button "コピーする"
        ← [certain: copied inside this answer] #11 14:00:41 AI answer (chatgpt.com, turn 3)
          ← [certain: same turn] #10 14:00:24 AI prompt (kind: OCR, chatgpt.com, turn 3, 1 attachment(s))
            ← [certain: attached to the prompt] attachment: pasted image
              ← [certain: same clipboard sequence number] #5 14:00:09 clipboard (image, ScreenClippingHost.exe) clip#120
                ← [certain: same clipboard sequence number] #4 14:00:09 screen capture (region, Snipping overlay) of OrderApp.exe "受注入力 - 受注管理"
```

(`samples/lineage-sample.jsonl`; golden files `tests/Truestep.Record.Render.Tests/golden/lineage-*`.)

The provenance is tracked **at operation time** — which content went onto the clipboard, which paste used it, which
capture produced an image — and joined when asked. truestep-record never writes into your files and never reads their content.

## Asking

| Where | How |
|---|---|
| CLI | `truestep-record lineage --excel "Book!Sheet!B3" \| --seq <n> \| --ref <eNN> [--lang ja\|en] [--json] [--recording <id>]` |
| MCP | tool `lineage(excel \| seq \| ref, lang?, recording?)` — read-only, from the recording only |
| Context pack | "Related data" shows a lineage line under typed values and pasted values when it reaches a copy, an AI turn or a capture ([context.md](context.md)) |
| F# | `Truestep.Record.Render.Lineage.build ja events target` → a `Node` tree; `render`, `summary`, `answer` (text or JSON) |

The Excel target accepts `Book!Sheet!B3`, `Sheet!B3`, `B3`, `[Book.xlsx]Sheet!B3` and `'Sheet name'!$B$3`; the book
matches with or without its extension. The target is the last recorded change of a range containing that cell.
A `--ref` target is an element's ref as the events carry it: for a web element seen both by UI Automation and by the
browser probe that is the canonical (DOM) ref ([browser.md](browser.md#one-element-identity)); the element table's
`aliases` name the other ref, which only events written before the two were matched carry.

## The walk

From the target back:

| Step | Linked to the step before by | Certainty |
|---|---|---|
| value change (`sheet_change`, `value_change`, `text_change`) ← `paste` | `causedBy` | certain when `causeConfidence` is `sameElement`, or the paste's `range` (Excel's selection) covers the changed cell; else inferred |
| value change ← `key` | `causedBy` | inferred: typed. The window that was in front just before (another application) is shown as a **low-confidence** "possibly copied by eye" step |
| value change with no cause | the same keyed hash as a clipboard content | inferred |
| `paste` ← `clipboard_update` | **equal `clipSeq`** | certain; no update with that number = **unknown** (clipboard history, the Office clipboard pane, copied before the recording). Without `clipSeq` (older recordings): the last clipboard change before the paste, inferred |
| `clipboard_update` ← `copy` / `cut` | the copy in the owner's process within 5 s whose `clipSeq` is just below the update's (no other change in between); an update without a known owner never matches a copy, and a capture with an equal `clipSeq` is tried first | certain; else inferred. A copy from an AI answer's copy button without a number: the change after it within 1 s in the same application — inferred, by timing (marked in the reason) |
| `clipboard_update` (history) | `history: true` → an earlier update with the same text hash | inferred, else unknown |
| `clipboard_update` (image — a bitmap format and no plain text: Office offers CF_BITMAP with copied cells and text, a browser's Copy image offers HTML — or OCR text) ← `screen_capture` | equal `clipSeq` | certain; a capture by the same tool within 60 s, inferred. Text owned by an OCR tool becomes an **OCR** step |
| `copy` ← Excel range | the copy's `range`; then the last recorded change of the cell at the asked cell's offset (B5 of a paste into B1:B10 → A5 of a copied A1:A10), followed further (recursion) | the range is certain, its last change inferred |
| `copy` ← AI turn | the copy's `aiTurn` → `ai_answer` ← `ai_prompt` (same `a…` ref) | certain. A copy in an AI chat without `aiTurn`: the last answer shown there, inferred |
| `copy` ← OCR / translation tool | the page's domain or the app's executable in the tool catalog | inferred (labelled) |
| `ai_prompt` ← attachment | `clipboard_image` with `clipSeq` → its clipboard update → capture | certain. A file / uploaded image: a screen capture up to 5 min before the prompt, inferred. Nothing linked: an image pasted into the same chat since the conversation's previous prompt, inferred ("image pasted into the same conversation 40 s before the prompt") |

Each step says why it is linked (`certain: …`, `inferred: …`) or why the trail ends (`?`, unknown). A step already
shown higher up is printed as "(see above)" (no cycles). JSON (`--json`) gives `{"summary", "tree"}` with
`{kind, seq?, t?, text, brief, link?: {kind: Certain|Inferred|Unknown, reason}, from: [...]}`.

## Tool catalog

`shared/tool-catalog.json` maps executables and web domains to a role — `ocr` (PowerToys Text Extractor, the snipping
tools' text action, OneNote's "copy text from picture" as a weak hint, Google Lens), `ai_chat` (chatgpt.com, claude.ai,
gemini.google.com, copilot.microsoft.com, and the ChatGPT / Claude / Copilot apps), `translate` (Google Translate,
DeepL), `capture` (Snipping overlay `ScreenClippingHost.exe`, `SnippingTool.exe`, ShareX, Greenshot, Lightshot). The
lineage builder labels steps with it; the recorder uses it to recognise capture overlays and desktop AI apps.

## What the recorder records for lineage

All additive within schema 0.2 ([event-schema.md](event-schema.md#lineage-fields)).

* **Clipboard sequence numbers** (`clipSeq`): `GetClipboardSequenceNumber`, read without opening the clipboard — in
  the keyboard hook when C / V / X / Insert / Delete go down (before the application acts on the key) and when the left
  mouse button goes down, and in the clipboard listener for each update. A number says *which* clipboard content,
  never what it holds.
* **Paste / copy / cut commands**: a click on a menu item, ribbon button or button named Paste / 貼り付け, Copy / コピー,
  Cut / 切り取り (plain commands only; "Paste Special…" is not) writes `paste` / `copy` / `cut` with `via: "command"`
  right after the click, so Excel's `SheetChange` is attributed to it. In a **popup menu** (Office's context menus
  and galleries: window classes `Net UI Tool Window`, `MsoCommandBarPopup`, `#32768`) every item of a "Paste Options"
  / 貼り付けのオプション group is a paste too (Keep Source Formatting, Match Destination Formatting, Keep Text Only,
  Values, Formulas, Transpose, Formatting, Paste Link, Picture). A menu closes as soon as the click is handled, before
  the element under the pointer can be looked up, so the menu's elements (labels, control types, rectangles, on-screen —
  no values; children queries on a worker of their own, off the input thread, 400 ms timeout and no retry, at most
  150 visited elements, 50 for heavy providers, skipped while the application is slow) are read when it comes to the
  front, and a press the hook saw while that menu was in front is resolved against them (on-screen items inside the
  menu window only). The menu is forgotten on pause and 0.5 s after it left the front. The clicked item keeps its name
  only when it is a command ([privacy.md](privacy.md)).
* **Excel ranges**: the Excel source keeps the selection of each Excel instance in memory (book, sheet, address from
  `SheetSelectionChange` — written as events only with `--selection`), so a copy / paste in Excel and Excel's clipboard
  update carry `range`. Selection changes are coalesced: the latest one, read at most every 250 ms.
* **Clipboard history**: an update owned by the Win+V host (`TextInputHost.exe`, …), or without an owner right after
  Win+V, is marked `history: true`.
* **Screen captures** (`screen_capture`, see below).
* **Desktop AI apps** (see below).
* **Pasted images in AI chats (browser)**: the extension reports a `clipboard_image` attachment without a number; the
  recorder gives it the `clipSeq` of the image pasted into the same browser process since its previous prompt
  (`LineageLinker`).

### Screen captures

* Triggers: the keys PrintScreen (full screen), Alt+PrintScreen (the window in front), Win+PrintScreen, Win+Shift+S
  (PrintScreen is now a named key: `key` with `keys: "PrintScreen"`), and a left button press while the overlay of a
  capture tool is in front or under the pointer.
* Region: only while a capture tool's **region overlay** is the foreground window does the mouse hook also queue the
  left button's **release**. The overlay is a window of a capture tool that covers the whole screen and is topmost
  (the snipping overlay also without the topmost style) — never the tool's editor or settings. The input consumer
  classifies the foreground window once per change and publishes the overlay's handle; the hook only compares the
  foreground window with it. A press and its release both in the overlay give the rectangle (rounded to 8 px); a
  release outside it or without its press gives nothing; the overlay is disarmed when the foreground changes and after
  2 minutes. A release the hook saw in the overlay counts even when the consumer has already seen the overlay close
  (tools close it on the release). An overlay that comes to the front while the left button is held (the classic
  Snipping Tool shows its capture form only once the drag has started) takes over that press when it was at most 1 s
  earlier (the hook keeps only whether the left button is down), also when the press landed on the tool's toolbar in a
  brief flicker while the overlay stayed armed; the consumer keeps the last press outside an overlay in
  memory for that second only. Otherwise the hook
  keeps no coordinates (as before: presses only, no movement). A click without a drag is a window capture (the window
  under the point).
* Windows under the region: the top-level windows in z-order at the press (the overlay's process and truestep-record
  excluded; minimized and cloaked windows skipped), sampled on a 16×16 grid so that a window hidden behind another
  does not count where it is hidden; the largest three. Applications that are not recorded (not allowed, password
  managers) appear as `{"exe": "(not recorded app)"}` with nothing else. Titles are redacted like every title.
* Element: once the overlay is gone, the UI Automation element at the region's centre — only for a recorded
  application that answers a ping, through the usual read-only element lookup.
* The event is written when the capture's result reaches the clipboard: an image owned by the capture's own tool (a
  pending capture of another tool stays pending), an image without an owner within 30 s of a PrintScreen key
  (recorded with the pseudo owner `PrintScreen`, never the application in front), or recognised text owned by an OCR
  overlay. Escape, or the overlay closing without an image (3 s), cancels a pending capture. An ownerless text change
  while a PrintScreen is pending is attributed to the window in front as usual. A topmost overlay covering one monitor
  (a secondary one too) counts as the overlay. A tool's image that arrives before the consumer has handled the
  overlay's release waits up to 300 ms for that region. The snipping overlay (`ScreenClippingHost.exe`, a packaged
  app) puts its image on the clipboard through the clipboard user service: the owner window is the service's
  `CLIPBRDWNDCLASS` window in `svchost.exe`. Such a delegated owner is the pending capture's tool when a capture is
  pending — for an image, or recognised text of a tool that reads text — else the change is not recorded (never
  attributed to the window in front); within 5 s of such an image it is the service's re-render of it (an alias). `clipSeq` is that update's number;
  `imageWidth` / `imageHeight` come from the first 12 bytes of the BITMAPINFOHEADER (never pixels).
* The capture tools' and the clipboard history's own clipboard changes are recorded **without an application** (formats
  and number only), even when the tools are not in the allow list: they hold no document content of their own.
  `truestep-record record --no-capture-lineage` (tray: settings) turns all of this off.
* A clipboard change that holds no format at all (Excel empties and re-renders its delayed formats after a paste) is
  not recorded; when the same process owned the content before it and it follows within 2 s, its number is an alias
  of that content, so a paste reading it still links; otherwise it is dropped without an alias.
* Not seen: a capture saved only to a file (no clipboard change) is not written; a capture tool that is not in the
  catalog is a plain clipboard change of its owner.

### Desktop AI apps

ChatGPT, Claude and Microsoft Copilot desktop apps (when allowed):

* **Prompt**: Enter in the app's **composer** (not Shift+Enter) or a click on its Send / 送信 button is a
  **candidate**. The composer is recognised by an adapter per app (control type plus the class / automation id of its
  prompt box; to be verified on Windows); Enter in any other field is nothing, and so is Enter in an empty composer
  unless images were pasted. The candidate is **confirmed** by at most two checks, 300 ms and 1.2 s after it (each only
  if the app answers a ping): the composer is now empty. Only the emptiness is used — UI Automation has no length
  property, and reading it through TextPattern would mean acquiring a control pattern, which truestep-record never does, so the
  value is read and dropped at once. Only a confirmed candidate becomes
  `ai_prompt`, with the time of the Enter / click; an Enter that commits an IME composition or inserts a line break,
  or a refused send, leaves the composer filled and gives nothing (no turn; pasted images stay for the next prompt). The focused element's value (the
  composer) is read **once, at that moment**, on the UI Automation worker — never for password fields or value-denied
  applications — classified with `shared/prompt-kinds.json` and hashed with `AiHash.Prompt` (the same key as the
  browser extension, so equal prompts give equal hashes); then dropped. It is kept as `promptText` only while the value
  window is on (the privacy filter checks again by event time). `site` is the executable.
* **Turns**: the conversation is the window title (keyed hash `AiHash.Conversation(key, exe, title)`); `turnIndex`
  counts the prompts sent in that window during this recording (not the conversation's real index).
* **Attachments**: images pasted into the app since its previous prompt (`clipboard_image` with their `clipSeq`).
* **Copy**: a copy / cut in the app (keys, or a Copy / コピー button) carries `aiTurn` = the window's latest turn.
* **Content in the app**: outside the value window the names of elements that are not labels (texts, list items,
  groups of the conversation) are dropped from events (also their name changes), their paths and the element table;
  the app's title (the conversation's) is always recorded as the app's name. On AI chat sites the page title is the
  site's name outside the value window — in the browser probe's events, and in the desktop events of a browser window
  that shows an AI chat tab, in windows under a capture and in the element table (kept inside the window, such rows are
  flagged for the short retention). A browser window is recognised by its title: the recorder keeps, **in memory
  only**, the comparable forms of page titles the extension reported and the site names for AI chat tabs. Per browser, the recorder
  retains up to 2,000 reported titles and 200 AI chat titles across disconnects, evicting the least recently seen.
  An evicted AI title also leaves the reported title cache and is treated as unreported until the extension reports
  it again. A window title that, without the browser's suffix (" - Microsoft Edge", a profile name,
  "and N more pages" / "他 N ページ"), equals one of them is such a tab (both compared redacted, whitespace
  collapsed, at most 200 characters; a title that only starts with one is another page). Beyond the window title,
  the names and titles the desktop sources record of that browser (tab strip items, the root pane "… - Microsoft
  Edge" in element paths, other windows' titles, the element table) have a known AI tab title replaced by the site's
  name, whichever tab is in front — only a whole name, a name that is the title followed by the browser's suffix
  (" - Microsoft Edge", " — Mozilla Firefox Private Browsing", with " and N more pages", tab states and / or a
  profile's name), or a tab-strip item followed by its states (" - Audio playing", " - Part of group …"); never part of another name ("受注一覧 - 受注管理 - Microsoft Edge"
  and "受注管理メニュー" stay for the title "受注管理"). When names are replaced, any one segment before
  " - Microsoft Edge" may be a profile's name (a custom profile "Taro" must not leak the title before the recorder
  learned it), so "受注管理 - 受注一覧 - Microsoft Edge" becomes "ChatGPT - 受注一覧 - Microsoft Edge" — the safer
  error. Recognising a window as the AI tab is strict: the segment must be a name Chromium makes itself ("Profile 1",
  "Personal", "Work", "[InPrivate]", …) or one the recorder learned from a click both sides reported (compared
  redacted). Titles longer than 200 characters compare by their first 200. The extension's
  report may arrive after the window's event (a title a page sets is reported about 1.3 s later, and a desktop source
  may read the window title well after the event's time): while the extension is connected, a desktop event whose
  browser window title shows no page title the extension reported (exactly: a reading of it without the browser's
  suffix, " and N more pages", tab states or a profile Chromium names itself or the recorder learned — not just any
  segment) waits for it, up to 3 s from when that title was first seen in that window, and the events after it wait
  with it: an event is written at most 6 s after its time (the 1.5 s ordering hold and the wait, which together are
  capped at 6 s). A window whose wait ended without the report (a page the extension never reports, such as a site
  that is not allowed or the browser's own pages) does not wait again for 60 s, also not for its next titles. A title
  the extension has not reported when its event is written becomes the browser's name ("Microsoft Edge"). That
  rule covers window titles, tab-strip names, and root pane or document names, including paths filled from the
  element catalog after fusion. A forced flush while an event is still waiting removes the root step's name.
  The event rule uses the event's capture time and applies for 7.5 s after disconnect, even if the event is released
  later. Element-table saves use a 3-minute grace period. They check captions of browser windows at any depth
  and preserve dialog and Picture-in-picture captions unless they end in a browser suffix. Disconnect history
  expires after 3 minutes. Title lookups use the matching browser connection's store when available. Otherwise,
  Brave, Vivaldi, Opera and other Chrome-identifying Chromium browsers use Chrome's title store.
  Reported non-AI titles follow the normal label redaction rules. Reported AI titles still receive the AI title scrub
  after the grace periods. A later title report does not rewrite events already saved.
  Outside the connection and grace periods, previously unseen titles follow the normal label redaction rules,
  including the fallback for titles naming ChatGPT, Claude, Gemini or Copilot.
* Not seen (to be verified on Windows): the composer text when Electron clears it before the read (a few ms; then the
  kind is `other` and there is no hash), when it is not exposed as a UIA value, or when a Send click moved the focus
  away from the composer (then it is not read and the send is not confirmed); which answer a Copy button belongs to
  (the latest turn is assumed); files chosen in the app's file dialog (the dialog is recorded, the chosen name is not);
  `ai_answer` (the end of an answer is not observable without reading its text).

## Keyed hashes

`promptHash`, `conversationHash` and `nameHash` are `AiHash` (Truestep.Record.Browser): HMAC-SHA256 under
`AiHash.DeriveKey(installation hash key)`, lowercase hex of the first 16 bytes, over NFC text with whitespace runs
collapsed (prompts), `site + "|" + id` (conversations) or the file name (attachments). The same derived key is sent to
the browser extension (`hashKey` in the policy message) and used by the desktop AI-app observer. Vectors:
`browser-extension/test/vectors/ai-hash.json`; prompt kinds: `tests/shared/prompt-kind-vectors.json` (both run by the
recorder's and the extension's tests).

## Export

OCEL ([export.md](export.md#lineage)): clipboard items keyed by `clipSeq`, `ai_turn` objects, attached files by name
hash, and the relationships `copied_from`, `pasted_to`, `attached_to`, `answered_by`, `captured_from`.
