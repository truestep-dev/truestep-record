# Browser probe (Chrome and Edge)

The desktop sources see a browser only from the outside: window titles and what Chromium exposes to UI Automation. Much
business work happens in web applications (order systems, ticketing, ERP front ends), and for those the page itself
tells more: which page of the application is open, which button was pressed, that a form was submitted and that a
validation error appeared. The browser probe is a Manifest V3 extension for Chrome and Edge that observes these facts
in the DOM, filters them for privacy, and hands them to the **running recorder**, so they end up in the same recording
as every other event — fused, filtered, numbered and linked by cause like the rest.

```text
 page (allowed origin only)
   content script ── observes DOM events, describes elements (role, name, short path), never values by default
        │ chrome.runtime.sendMessage
   service worker ── policy (allowed domains, value window, pause), URL reduction, title redaction,
        │            rate limit (per tab and total), batching (250 ms / 50 events)
        │ Native Messaging: stdio, 4-byte little-endian length + UTF-8 JSON
   truestep-record-browser-host.exe ── started by the browser per connection; relays, counts what it must drop
        │ named pipe \\.\pipe\truestep-record-browser-<user SID>  (current user only, both ends checked)
   recorder (`truestep-record record` or the tray app)
     BrowserSource : ISource ── validates, maps to RawEvent, sends the policy
        │ Channel<RawEvent>
     FusionStage ─▶ PrivacyFilter (domain + value checks again) ─▶ EventEncoder ─▶ store
```

## What it looks like

`samples/browser-sample.jsonl` rendered by `truestep-record view` (outside the value window, so no page text):

```text
+2.100 #2   tab     t1 "受注一覧 - 受注管理" "https://orders.example.com/orders" (msedge.exe)
+5.420 #3   click   e1 Hyperlink "/Group/Table[@Name='受注']/Hyperlink" (msedge.exe)
+6.030 #4   nav     t1 "受注 [number] - 受注管理" "https://orders.example.com/orders/:id" (msedge.exe)  causedBy=#3
+9.500 #5   focus   e2 Edit "金額" #amount (msedge.exe)
+12.800 #6  ~       e2 Edit "金額" #amount → <not read> (msedge.exe)
+14.200 #7  click   e3 Button "請求書発行" #issue (msedge.exe)
+14.250 #8  submit  e4 Group "Invoice" #invoiceForm (msedge.exe)  causedBy=#7
+14.610 #9  status~ e2 Edit "金額" #amount → "invalid" (msedge.exe)  causedBy=#7
+14.900 #10 alert   e5 Group "/Group/Group[@AutomationId='invoiceForm']/Group" alert → <not read> (msedge.exe)  causedBy=#7
+31.070 #11 click   e6 Button "削除" (msedge.exe)
+31.120 #12 dialog+ d1 "confirm" ["OK", "Cancel"] (msedge.exe)  causedBy=#11
+33.400 #13 dialog- d1 "confirm" ["OK", "Cancel"] → "Cancel" (msedge.exe)
```

The digest adds the pages visited and the page alerts / validation errors
(`tests/Truestep.Record.Render.Tests/golden/digest-browser.txt`).

## Decisions

| Question | Decision | Why |
|---|---|---|
| Who writes the store | the recorder only | the store has one writer (`recorder.lock`); events need fusion, the privacy filter, `seq` and `causedBy` like every other event |
| Recorder not running | the host drops events and counts them; the extension is told so and stops observing | no second writer, no buffering of page data outside the recorder |
| Native host | a separate small executable, `truestep-record-browser-host.exe` (`src/Truestep.Record.BrowserHost`) | the browser starts it by the absolute path in the host manifest and passes only the caller origin, so a subcommand of `truestep-record.exe` would need argument sniffing; a separate exe keeps the code that runs on every browser start small and free of the collector (no UI Automation, no COM, no store) |
| Host ↔ recorder | named pipe `truestep-record-browser-<SID>`, created by the recorder with `PipeOptions.CurrentUserOnly` (the ACL admits the current user only); the host connects with `CurrentUserOnly` too, so it refuses a pipe created by another user (squatting) | local, per user, no port, no network code |
| Framing | the same on both legs: 4-byte little-endian length + UTF-8 JSON object; at most 1 MB per message (the browser's limit), events per batch ≤ 100 | one parser, tested on Linux |
| Direction | one way for events (page → recorder); the only messages towards the extension are the policy and status | the extension cannot be commanded to act; there is no message that makes it click, type, navigate or change the page |
| Source of truth | the recorder: allowed domains, the value window, pause and JS-dialog observation come from `truestep-record record` options or the tray settings; the host passes the policy to the extension on connect and on every change | one place to decide what is recorded, like the application allow list |
| Default | nothing observed: no content script runs anywhere until a domain is allowed **and** the user granted the extension access to that domain | mirrors the application allow list |
| Schema | schema 0.2 with additive changes only: new verbs (an open set), a new ref prefix `t…` for tabs, the replay facts of clicks; AI chats add the `AiTurn` subject and two payloads | see [Mapping to the event schema](#mapping-to-the-event-schema), [AI chats](#ai-chats) and the open question about a `Page` subject kind |

## Policy: domains, values, pause

* **Allowed domains** — `truestep-record record --allow-domain orders.example.com,*.intra.example` (repeatable), tray:
  *Settings… → Web sites to record*. `example.com` is that host only; `*.example.com` is `example.com` and every
  subdomain. Scheme (`http` / `https`) and port are not part of the match. There is no "all sites" wildcard.
* **The extension attaches nothing elsewhere.** It has no host permissions at install time
  (`optional_host_permissions: ["*://*/*"]` only — one pattern: Chromium grants a requested pattern such as
  `*://localhost/*` only when it lies within a single listed pattern, and `http://*/*` + `https://*/*` together do
  not count). For the allowed domains it asks the user for access (the options page shows
  *Grant access*, a browser prompt — a user gesture is required), then registers the content script dynamically
  (`chrome.scripting.registerContentScripts`) for exactly those origins and injects it into tabs already open on them.
  When the policy no longer allows a domain, the script is unregistered and running copies are told to detach their
  listeners. The service worker drops any message from a frame whose origin is not allowed (a frame on an allowed
  page that comes from another origin is not observed either).
* **Value window** — values are governed by the time-boxed value permission of the recorder ("入力値を n 分間記録する",
  5 / 15 / 30 minutes in the tray; it ends by itself, and pause or screen lock end it). Outside the window the probe
  records facts and roles only. Inside it, on allowed domains:
  * the text of alerts and live regions, validation messages and JS dialog messages is recorded;
  * the value of an ordinary field is recorded on `change`;
  * never: password fields, `autocomplete` `cc-*` / `current-password` / `new-password` / `one-time-code`, fields
    whose name / id / autocomplete look like card, CVV, PIN, IBAN, OTP, token or secret fields, hidden inputs,
    file inputs.

  The window's end time travels with the policy, so the extension stops sending text on time even if a policy
  update is late; the recorder's privacy filter checks the window again by event time and turns text that arrives
  outside it into `NotRead` (defence in depth).

  The window is the same one the desktop sources use: `RecorderConfig.ValuePermission`, by default the data
  directory's `values.json` (`RecordingStore.Values`), started from the tray (*Record typed values* → 5 / 15 / 30
  min), `truestep-record values --for <min>` or `truestep-record record --values-for <min>`, and stopped by *Stop recording values*,
  `truestep-record values --stop`, pause, screen lock / sign-out / sleep / disconnect, or the end of the recording. Every
  start, renewal and end raises `Changed`, so the host pushes the new policy at once (expiry is caught by the policy
  poll and by the end time in the policy). The recording carries `values_on` / `values_off` around it
  ([context.md](context.md#value-recording)).

  Text kept inside the window goes through the **value rule** (`PrivacyFilter.RedactValue`, then 200 characters):
  order, invoice and phone numbers stay; e-mail addresses, payment-card-like numbers (Luhn-valid whole digit groups)
  and My Number-like numbers are masked ([privacy.md](privacy.md#value-recording-for-a-limited-time)). Outside it
  nothing of the page's text is kept. A browser on the value deny list (`--value-deny msedge.exe`) gets no page text
  and no content names even in the window (the extension may still send them; the recorder drops them). Window-only
  data is flagged in the store and redacted after the value retention (7 days). A context pack ([context.md](context.md)) shows the page in front (title and
  reduced URL), submits, validation messages and alerts — with their text only when it was recorded in a window.

  In code the window is `IValuePermission` (`Truestep.Record.Collector.Pipeline`: `IsActive(at)`, `ExpiresAt`, `Changed`),
  passed as `RecorderConfig.ValuePermission`; `ValuePermission` is a minimal implementation. The `BrowserSource`
  sends a new policy as soon as `Changed` fires and polls once a second (natural expiry, pause). `truestep-record record`
  has no switch for the window: from the command line the probe records facts only.
* **Pause** — `truestep-record pause` (or the tray) pauses the probe too (the policy says `paused`; the content scripts stop
  sending). The options page has its own *Pause in this browser* switch, kept in the extension's local storage.
* **JS dialogs** (`alert` / `confirm` / `prompt`) — off by default; `--browser-dialogs` (tray: *Observe JS dialogs*).
  See [JS dialogs](#js-dialogs-main-world-trade-off).

## What is observed

Event-driven only: listeners in the capture phase (passive) and one `MutationObserver`; no periodic DOM walks, no
polling of the page.

| Fact | DOM signal | Verb | Notes |
|---|---|---|---|
| page shown | content script start (a prerendered page: once it is activated), `pageshow` (back/forward cache), Navigation API `navigatesuccess` / `popstate` / `hashchange` for single-page applications when the reduced URL (path or `#/` route) changes | `navigate` | URL reduced (below); title redacted |
| tab activated | `chrome.tabs.onActivated`, `chrome.windows.onFocusChanged` (service worker) | `tab_activate` | only for tabs on allowed origins (the extension cannot even read other tabs' URLs: no `tabs` permission); `tab_leave` for the reported tab that was in front before (tab id and time; also when the active tab starts loading a site that is not allowed), which the recorder uses for its window ↔ tab mapping and never writes |
| title changed | `MutationObserver` on `<title>` | `title_change` | redacted like window titles; debounced 1 s |
| mouse click | `click` with `isTrusted` and `detail ≥ 1`; time = the preceding `pointerdown` on it | `click` (`detail` 1, 3, …), `double_click` (`detail` 2, 4, …: the second press, as the input hook classifies it; the `dblclick` event is not used) | the element is described, not the pointer position; with the [replay facts](#replay-facts-of-a-click) `uniq` and `target` |
| keyboard activation | `click` with `isTrusted` and `detail = 0` (Enter / Space on a button or link) | `invoke` | the hook already reports the key |
| submit | `submit` | `submit` | the form, never its fields' values |
| field changed | `change` | `value_change` (text fields, selects), `toggle_change` (checkbox, radio, `on` / `off`) | value only inside the value window, never for sensitive fields |
| focus | `focusin`, at most one per 250 ms | `focus` | |
| validation error | `aria-invalid` becomes `true` / goes away (attribute observer) | `itemstatus_change` | `after`: message (`aria-errormessage` / `aria-describedby`) in the value window, else the word `invalid`; `Empty` when cleared |
| alert / live region | an element with `role=alert` / `alertdialog` / `status` or `aria-live` (`polite`, `assertive`) is added, shown (also by un-hiding a wrapper), or its text changes | `alert_show` | text only in the value window; otherwise the fact and the role; at most one per region per 500 ms (cooldown) |
| JS dialog (opt-in) | main-world wrapper of `alert` / `confirm` / `prompt` | `dialog_open`, `dialog_close` | message in the value window; `confirm`'s answer as `OK` / `Cancel`; never `prompt`'s input |

Only trusted events (`isTrusted`) are recorded: what the page's own script does with `element.click()` or synthetic
events is not a user action.

### Describing an element

The content script turns the event target into a small description; nothing else of the page is sent.

* **role** — the explicit `role` (first token), else the implicit ARIA role of the tag (`button`, `a[href]` → `link`,
  `input[type=checkbox]` → `checkbox`, `select` → `combobox`, `textarea` → `textbox`, `form`, `main`, `nav` →
  `navigation`, `table`, `tr` → `row`, …). A click on a `<span>` inside a button is reported on the button: the
  nearest ancestor (at most 5 up) with an actionable role, like the desktop click rule.
* **accessible name** (simplified, conservative; no full accname computation). Outside the value window only UI
  text names an element: `aria-label`; `aria-labelledby` only when it points at a `<label>`, `<legend>`, `<caption>`
  or column header; a form control's `<label>`, `title`, `placeholder`; a fieldset's legend, a table's caption; and the
  own text of buttons, tabs, menu items, switches, checkboxes and radios (a row header — `th scope=row`,
  `role=rowheader`, or a `th` without `scope` that starts a body row with data cells — is the record's data, not a
  label). Links, options, tree items, headings, list
  items, cells and rows stay unnamed unless they have an `aria-label` — their text is page data (a customer's name in a
  link, an order number in a heading); so do checkboxes and radios inside table / grid rows (their label is the row's
  record), and dialogs titled by a heading. Inside the value window the fuller names are used (any `aria-labelledby`,
  `alt`, the own text of those roles). Whitespace collapsed, at most 80 characters. Each name (element and path step)
  carries its source: `nameSource: "label"` (UI text, allowed always) or `"content"` (taken by a value-window rule).
  The recorder applies the rules again by event time: outside the value window it drops every `content`-sourced or
  unmarked name, and the names of links, options, tree items, headings, list items, cells, rows and headers whatever
  their source (also an `aria-label` name), in the event and in the element table.
* **tag**, **input type**, **id** — the DOM `id` only when it looks stable (no runs of 3 or more digits, no UUID / long
  hex, not a framework-generated id such as `:r1:`, `ember123`, `mui-…`), with **idCount**: whether another element of
  the document (or one of its open shadow roots) has the same id (1, or 2 = two or more; left out when it could not be
  told), and **inShadow** for an element inside a shadow root.
* **path** — a short stable path of at most 6 steps: the landmarks (`main`, `navigation`, `banner`, `contentinfo`,
  `complementary`, `search`, `region` and `form` with a name), dialogs, tables / grids, tab lists, menus and named
  groups (`fieldset`) above the element, then the element itself. No sibling indexes, no CSS classes.
* **sensitive** — the field is a password / card / OTP-like field (above): its value is never sent.

### URLs and titles

* The URL is reduced to `origin + path`; query string and fragment are dropped — except a hash route (`#/…`,
  `#!/…`), which single-page applications use as their path: it is kept, reduced the same way, and cut at the first
  query-like character — `?`, `&`, `;` or their escapes `%3F`, `%26`, `%3D` (`/app/#/orders/48213?tab=2` →
  `/app/#/orders/:id`, `#/list&filter=sato` → `#/list`). Plain anchors (`#top`) are dropped.
* A segment that carries a parameter (`=`, `&`, `?`, also escaped: `#/reset/pw=hunter2`, `/filter/name=sato`) becomes
  `:q`; matrix parameters (`;a=b`) are dropped.
* Path segments that look like identifiers become `:id`: all digits, or containing 3+ digits in a row, UUIDs, hex
  strings of 8+ characters, and long (16+) mixed letter-digit tokens; an e-mail address becomes `:email`.
  `https://orders.example.com/orders/48213/invoice?draft=1#top` → `https://orders.example.com/orders/:id/invoice`.
* Free text becomes `:name`: segments with non-ASCII letters, spaces or other special characters (anything but
  letters, digits, `.`, `_`, `~`, `-`), longer than 24 characters, or right after a people collection (`users`,
  `customers`, `people`, `members`, `accounts`, `profiles`, `employees`, `contacts`, …): `/users/yamada-taro` →
  `/users/:name`. The segment after `search` / `q` / `query` / `tag` becomes `:q`.
* A segment of letters (also with `-`, `.`, `_`) right after a plural collection noun (lower-case, ending in `s`:
  `orders`, `tickets`) is a record key and becomes `:id` (`/orders/sato`, `/orders/sato-taro` → `/orders/:id`), unless
  it is a common route word (`new`, `edit`,
  `list`, `view`, `detail`, `settings`, `search`, `pending`, `draft`, … — the same list in both reducers). This can
  template a real route word that is not on the list (`/tickets/escalated` → `/tickets/:id`); losing a route word is
  the price of not recording a customer's name.
* **Path reduction is best effort.** It recognises identifiers, parameters and names by their shape and position, not
  by meaning. What can still slip through: a key after a singular or unknown collection (`/order/sato`,
  `/kunde/sato`), a key that is also a route word (`/orders/open` when `open` is a customer code), a name in a
  short ASCII slug after a segment that is not a plural collection (`/case/sato-2`). Allow only sites whose URLs
  you are willing to have recorded in this reduced form; query strings are never recorded.
* The page title is redacted like window titles (URLs, e-mail addresses, 7+ digit runs, 200 characters).
* **URLs inside labels** — page titles, element names, link texts here, and every UI Automation name, window title
  and element-path step the desktop sources record (the browser's tab strip, history, its address-bar dropdown) — are
  reduced conservatively, in layers:
  1. **Safety.** A label is cut to 512 characters first and scanned forward by whole characters, without a URL
     parser and without converting host names (no punycode), repeatedly until it no longer changes (so reducing a
     reduced label changes nothing); anything unexpected gives `[url]`. A label never stops the recording.
  2. **Queries, whatever the host.** A `?`, `#`, `&` or `;` (also `%3F`, `%23`, `%26` and the small forms `﹖ ﹟ ﹠ ﹔`)
     in text that looks like part of a URL and that starts a parameter with an ASCII key (`k=v`, `k=`) — or, for
     `?` / `#`, a token of 16+ URL characters — is dropped **up to the next delimiter**: `" - "`, `" | "`, `" – "`,
     `" — "`, a line break or the end; a quote, an angle bracket or a closing CJK bracket ends it too, unless more
     parameters follow (`?name=O'Brien&token=…` goes whole). URL-like: its run of non-space text, or an earlier one
     since the last delimiter, has `/`, `.` or the `:` of a scheme or a port (not `Re:`, `fix:`, `Meeting:` or
     `10:30`); a single ASCII word before `?` (`intranet?sid=…`); or a query was already dropped in the label (then
     `… - y&token=…` goes too). Query values may contain spaces (`?q=sato taro`); `bit.ly/x?token=…`,
     `intranet/a?t=…` and `server01:8080/app?t=…` lose their query without being recognised as URLs, while
     `Re: 見積の件 #案件=A社` and `会議室予約: 10:00-11:00 #会議室=A` stay.
  3. **URLs whose path is templated** like a page URL's (`:id`, `:name`, `:email`, `:q`): an explicit `scheme://` (any
     letter case, also full-width `ｈｔｔｐｓ：／／`; for http(s) also `http:/` and backslashes), `//host`, and
     scheme-less `localhost`, IP addresses and ASCII host names with a common top-level domain followed by a path
     (`README.md#install`, `main.py#L10`, `10.0.0.0/24`, `東京.大阪/名古屋` are not URLs). Hosts keep their text
     (ASCII lower-cased); non-ASCII hosts are left as written (their query still goes by layer 2). A recognised
     URL's query goes to the next delimiter; its fragment too, unless it is a hash route (`#/orders/48213` →
     `#/orders/:id`). A path ends at whitespace, quotes, CJK punctuation and at Japanese text glued to an ASCII
     segment (`…/48213を開く` → `…/:idを開く`); words after a space in a path (`/files/my annual report.pdf`) are kept
     as text.
  4. **Credentials** are dropped: `user:pass@` when the user part is a name (not `mailto:`, `sip:`, `tel:`) and what
     follows is a host in a URL (a path or a port after it, a recognised host) or the password looks like one (4+
     characters with a digit or a symbol: `taro:hunter2@intranet`, `admin:hunter2@社内サーバ/app`,
     `ssh deploy:Pa55w0rd@10.0.0.5`), wherever it starts (`、taro:…`, `接続先:taro:…`, `{taro:…}`, `「taro:…」`), also
     with one space in the password before a path or port (`taro:hunter 2@db01/x`); `admin@` before a recognised
     host. Never across a path separator (`node_modules/@types/node`, `packages/@scope/pkg` stay), and not
     `Meeting:10:30@RoomA`, `app.py:12@main`, `Version:1.2@beta`, `Status:OK@server01`. After a single-label host
     with a port or followed by a query (`server01:8080/…`, `intranet/x?…`), path segments that are long tokens (16+
     letters and digits, or 20+ mixed-case letters) become `:id`; relative paths (`refs/heads/…`,
     `src/LongName/x.cs`, `x/IMG_20261122_103015`) and the paths of non-ASCII hosts are kept as written.
  5. `javascript:` keeps nothing up to the next delimiter, `data:` only its media type.

  The rows of Chromium's address-bar dropdown (`OmniboxResultView` and the other `Omnibox…` classes, not the address
  bar itself) and every element inside them are recorded without names, and element paths carry no names from the
  dropdown down: they list history, open tabs and search suggestions — sites that are not allowed and the text being
  typed.
* The same reduction runs in the extension (TypeScript) and again in the recorder (C#); both are tested against the
  same vectors (`browser-extension/test/vectors/url.json`; `labels.json` for URLs inside labels; and
  `label-fuzz.json`, a fixed-seed corpus of 2,000 generated labels with astral, zero-width and combining characters —
  both sides must give the same output, idempotently, each in under 50 ms; regenerate it with
  `node test/gen-label-fuzz.ts` after an intended rule change).

### JS dialogs: main-world trade-off

An extension cannot see `alert` / `confirm` / `prompt` from its isolated world: they are functions of the page's own
JavaScript world. Seeing them needs a small script registered in the page's **main world** that wraps the three
functions and reports the call to the isolated content script (a `CustomEvent` on `document`). The trade-off:

* the wrapper is visible to the page (it can notice that `window.alert` is not native) and runs in the page's world —
  the only place where the probe changes anything in the page's JavaScript environment (not the DOM);
* the page can forge the notification (dispatch the same event): a forged dialog in an allowed page would be recorded
  as one. The isolated side accepts at most one open and one close per 500 ms and only well-formed messages.

The wrapper is registered for `document_start` and, like the content script, also injected (main world) into tabs
that were already open when observation started — a registered script only runs on the next load, so a page loaded
before the policy arrived would otherwise never report a dialog. It wraps only once when injected twice.

Hence **off by default**. Without it, the native dialog that Chromium draws may still be seen by the desktop sources
(UI Automation) as a dialog of the browser process, with its title (e.g. "orders.example.com says") and buttons.
`beforeunload` prompts are not wrapped.

## AI chats

The question this answers later: *where did this value come from?* — "copied from the answer of turn 3 of a
chatgpt.com conversation, whose prompt was an OCR prompt with an attached image". On an AI chat site **that the user
allowed like any other site** (`--allow-domain chatgpt.com`; AI sites get no exception from the domain gate and the
grant), the probe reports three more facts:

| Fact | DOM signal | Verb | What is sent |
|---|---|---|---|
| prompt sent | Enter (without Shift, not while the IME composes) in the composer, or a click on the send button — confirmed by a new user message (or the composer emptying) within 5 s | `ai_prompt` | turn index, prompt kind, keyed prompt hash, attachments (kind, keyed name hash, size, modification time), conversation hash; the prompt text only inside the value window |
| answer written | the turn's assistant message exists, is not empty and is no longer streaming (no stop button, the site's own streaming flag off) after a quiet period of 1.5 s without changes | `ai_answer` | turn index, conversation hash |
| copy from an answer | a click on an answer's copy button, or a `copy` event whose selection lies inside one answer | `copy` | the copy button (or the answer) as the element, turn index, conversation hash |

* **Sites:** `chatgpt.com` (and `chat.openai.com`), `claude.ai`, `gemini.google.com`, `copilot.microsoft.com`. Each has
  an adapter (`browser-extension/src/ai/adapters.ts`) that lists where the site keeps its composer, send / stop / copy
  buttons and user / assistant messages — stable attributes first (`data-message-author-role`, `data-testid`,
  `data-is-streaming`, `aria-label`, custom element names such as `user-query` / `model-response`), then generic
  fallbacks (a `contenteditable` textbox, buttons labelled *Send* / *送信*, *Stop* / *停止*, *Copy* / *コピー*). The
  sites change their markup without notice; the adapters will drift.
* **When the adapter does not understand the page** (no composer found: a login page, a redesign), the page is
  *unrecognised*: nothing AI-specific is reported, the ordinary page events continue, and the health shows
  `ai adapter: chatgpt.com unrecognised` (options page: *AI chats*; recorder: the `Browser` source health detail).
  When the composer is found but the user messages are not, the page is *partial*: prompts are still reported, with a
  turn counted in the page (`partial`), and answers / copies are matched to the last assistant message.
* **Turn index** — 1-based: the number of user messages up to the prompt (an answer and a copy take the number of user
  messages before them). Sites that unload old messages of long conversations (virtualized lists) can make it too small.
* **Conversation** — the id in the URL (`/c/<id>`, `/chat/<id>`, `/app/<id>`, `/chats/<id>`), sent only as a keyed
  hash. A new chat gets its id a moment after the first send: the prompt waits for it (URL change) up to 5 s and is
  sent without a conversation hash otherwise. The recorder gives a turn one `a…` ref per (conversation hash, turn) —
  so the prompt, its answer and every copy out of it share a ref, also across tabs — and per (tab, page, turn) when
  there is no conversation hash.
* **Prompt kind** — keyword rules in `shared/prompt-kinds.json` (ja / en; `ocr`, `transcribe`, `translate`,
  `summarize`, `table`, `extract`, `code`, else `other`), shared with the recorder's other sources and tested with
  `tests/shared/prompt-kind-vectors.json`. The text is normalized (NFKC, lower case); Japanese terms match anywhere,
  English ones at the start of a word; the first kind in the list order wins ("画像の文字を読み取って表にして" is `ocr`).
* **Hashes** — HMAC-SHA256, first 16 bytes as 32 hex characters, under a key the recorder sends in the policy
  (`hashKey`, base64): `AiHash.DeriveKey` of the installation key, a purpose-bound sub-key, so the key that reaches the
  browser cannot reproduce the installation's value hashes. Prompt: of the text in NFC with white-space runs as one
  space, trimmed; conversation: of `<origin>|<id>`; attachment: of the file name in NFC. The extension imports the key
  as a non-extractable WebCrypto key; it derives nothing itself, and **without a key it sends no hash at all** (never
  an unkeyed one); the service worker and the recorder drop hashes when no key was handed out, and anything that is not
  32 lower-case hex characters. Vectors: `browser-extension/test/vectors/ai-hash.json` (TypeScript and C#).
* **Attachments** — a file chosen in the site's file input (`change`), files dropped on the page (`drop`), files pasted
  into the composer (`paste`; images become `clipboard_image`). Only `File.name` (hashed), `size` and `lastModified`
  are read — never the contents (the no-actions test also rejects `FileReader`, `arrayBuffer()`, `text()`,
  `createObjectURL` and clipboard reads in the sources). A pasted image is linked to the clipboard by the recorder:
  the input hook's paste carries the clipboard sequence number (`clipSeq`). Attachments removed again before sending
  are not noticed.
* **Prompt text** — read in the content script only to classify and hash; it leaves the page only inside the value
  window (`promptText`), and the recorder keeps it only when the window was on at the event's time (value rule:
  e-mail addresses, cards and My Numbers masked, 200 characters), never for a browser on the value deny list.
* **Copies** — the page reports `copy` with the turn; the recorder fuses it with the input hook's Ctrl+C `copy` (same
  browser process, 300 ms) and keeps both sides' payload fields (`aiTurn` from the page, the clipboard sequence number
  from the hook). A hook copy in a browser with a connected host waits up to 3 s for the page's report, like a click.
  A click on a copy button gives no key press: its `copy` stands alone and is linked to the clipboard change by time.
* **Streaming** does not spam: while an answer is written the probe watches the page (one extra `MutationObserver`,
  only between a send and the end of its answer, at most 3 minutes) and looks at the answer only after 1.5 s
  without changes; one `ai_answer` per turn. Regenerated answers and answers to prompts sent elsewhere (another
  device) are not reported.

### Checking the adapters on the real sites

The tests run on minimal DOM snapshots written to mimic each site (`browser-extension/test/fixtures/*.html`); they
drift from the real sites. To check an adapter without an account, save a real conversation page from a logged-in
browser (*Save page as → Webpage, Complete*), serve the saved folder from a local web server under the site's
host name (a `hosts` entry `127.0.0.1 chatgpt.com` and a local HTTPS server with a self-signed certificate, or simpler:
allow `localhost` and temporarily add `localhost` to the adapter's `hosts` in a development build), then type into the
saved composer and click its buttons: the saved page has no scripts that answer, so simulate the answer by editing the
DOM in DevTools (add an assistant message, remove the stop button) and watch `truestep-record view`. The options page shows
whether the adapter recognised the page.

## Mapping to the event schema

Schema 0.2 with additive optional fields only (the replay facts of clicks; [event-schema.md](event-schema.md#replay-facts)).

| Field | Browser events |
|---|---|
| `source` | `["Browser"]` (the schema's `Browser` source), or `["Browser", "Input"]` when fused with the hook's click |
| `app` | `{pid, exe, title, tech}`: the browser's main process (`chrome.exe` / `msedge.exe`; the host walks its parent processes; fallback from the user agent), `title` = the page title (redacted), `tech` = `Chromium` |
| `subject.kind` | `Element` for DOM elements; `Window` for the page / tab (`navigate`, `tab_activate`, `title_change`); `Dialog` for JS dialogs |
| `subject.ref` | elements `e…` from the same ref registry as the desktop sources (identity: browser kind + pid + tab + frame + a per-document element number), so the element table lists them; tabs `t…` (new prefix: a browser tab; keyed by browser kind and pid, so Chrome's and Edge's tabs stay apart even when the pid is unknown); JS dialogs `d…` |
| `subject.topLevelRef` | the tab's `t…` |
| `subject.controlType` | the ARIA role mapped to the UI Automation control type Chromium itself would expose (`button` → `Button`, `textbox` → `Edit`, `link` → `Hyperlink`, `combobox` → `ComboBox`, landmarks → `Group`, `row` → `DataItem`, …), so element paths use the same vocabulary as desktop ones |
| `subject.name` | the accessible name (element), the page title (tab) |
| `subject.automationId` | the stable DOM `id` (Chromium's UI Automation AutomationId is the DOM id as well) |
| `subject.path` | an [element path](event-schema.md#element-paths) relative to the page: `/Group[@Name='Order']/Button[@Name='請求書発行']`; step predicates as usual (`@AutomationId` = stable DOM id, else `@Name`) |
| `subject.url` | the reduced URL (with a reduced `#/` route when the page has one), on every browser event |
| `before` / `after` | `value_change`: `after` = the value as `Plain` inside the value window (becomes `Text`), else `NotRead`; `toggle_change`: `on` / `off`; `itemstatus_change`: message or `invalid` / `Empty`; `alert_show`: the text inside the window, else `NotRead`; `dialog_open`: the message inside the window; `dialog_close`: `OK` / `Cancel` |
| `payload` | `Element` (`property`: `value`, `checked`, `aria-invalid`, the role for `alert_show`; `frameworkId`: `DOM`); `Input` for `click` (with `uniqueness` / `target`, below); `Dialog` (`title` = `alert` / `confirm` / `prompt`, `buttons` `["OK"]` or `["OK", "Cancel"]`, `text` empty — the message is `after`, filtered like every page text); none for `navigate` / `tab_activate` |

New verbs (verbs are an open set; listed in [event-schema.md](event-schema.md#verbs-and-payloads)): `navigate`,
`tab_activate`, `submit`, `alert_show`, `ai_prompt`, `ai_answer`. Reused: `click`, `double_click`, `invoke`, `focus`,
`value_change`, `toggle_change`, `itemstatus_change`, `title_change`, `dialog_open`, `dialog_close`, `copy`.

AI chats ([AI chats](#ai-chats)): `ai_prompt` and `ai_answer` have an `AiTurn` subject (`ref` `a…`, `topLevelRef`
the tab, `url`, `conversationHash`, `turnIndex`) and the payloads `AiPrompt` (`site`, `promptKind`, `promptHash?`,
`promptText` — `Text` inside the value window, else `NotRead` —, `attachments[]` of `{kind, nameHash?, size?, mtime?,
clipSeq?}`) and `AiAnswer` (`turnIndex`); a `copy` out of an answer is an input on the copy button (or the answer)
with payload `Input` and `aiTurn` = the turn's `a…` ref.

```text
+3.210 #14  ai>     a1 turn 3 "https://chatgpt.com/c/:id" ocr +image(50.9KB) +clipboard_image(8.8KB) clip#41 (msedge.exe)
+9.870 #15  ai<     a1 turn 3 "https://chatgpt.com/c/:id" (msedge.exe)
+12.400 #16 copy    e7 Button "Copy" from a1 (msedge.exe)
```

### Replay facts of a click

With each `click` / `double_click` the content script sends two small facts ([event-schema.md](event-schema.md#replay-facts)),
computed in the page with the same rules as the element's description (`src/replay.ts`):

* **`uniq`** → `uniqueness`: how many elements of the document have the clicked element's role and the same stable id
  (`automationId`), the same accessible name (`name`, by `describe()`'s naming rules — outside the value window only UI
  labels name elements, so page data never decides a count), and the same `describe()` path and own predicate (`path`).
  Counting stops at 2; it looks at the elements of that role only, at most 2000 of them, and the whole scan has at most
  20 ms, else `uniq` is left out. Only the counts leave the page; the recorder keeps the name count only when the name
  is a label name the record keeps, and writes the counts with `scope: "page"`.
* **`target`**: `enabled` (not `:disabled`, no `aria-disabled="true"` on it or an ancestor), `offscreen` (hidden, no
  layout box, or a box outside the viewport), `readOnly` (value roles: `readonly` / `aria-readonly`), `patterns`: the UI
  Automation patterns Chromium exposes for the role (`button` / `link` / `menuitem` → `Invoke`; `checkbox` / `switch`
  → `Toggle`; `radio` / `option` / `tab` → `SelectionItem`; `textbox` → `Value`; `combobox` → `Value`,
  `ExpandCollapse`; `aria-expanded` → `ExpandCollapse`). `ScrollItem` is not claimed for page elements.

The service worker and the recorder accept only counts 0–2, booleans and known pattern names. `enabledAt` is not
recorded for page elements (the probe does not observe enabled-state changes).

### One element identity

The same web button is seen twice: by UI Automation (Chromium's accessibility tree, through the input hook's
`ElementFromPoint`, focus and property events) and by the page (the DOM). Without help it gets two refs (`e12` from UI
Automation, `e40` from the probe). The recorder makes them one element — **conservatively**: a wrong merge (two
different elements under one ref) is worse for a replaying consumer than two refs for one element.

* **Paths.** UI Automation paths of web content are rebased onto the page: they start below the page's `Document`
  ([event-schema.md](event-schema.md#element-paths)) — the `Document` directly under Chromium's render widget host
  window, the `Document` that *is* that window (Edge 158 raises value events on it), or the `Document` with Chromium's
  root web area id (`AutomationId='RootWebArea'`; Edge 158's hit-testing reaches the page through ten or so of the
  browser's own panes, `BrowserRootView` … `View`) — whichever wrappers lie above it; the outermost such `Document`
  is the page, an iframe's stays a step. Clicks and value changes of one field get one path. Browser UI and anything
  not recognised this way stays window-relative and is never matched.
* **Which tab a window shows — direct evidence only.** A title is never enough (a tab on a site that is not allowed
  is unknown to the recorder and can have the same title). A browser window (`w…`) is mapped to a tab only:
  1. by a click both the input hook (in that window) and the page (in that tab) reported, or
  2. by the probe's `tab_activate`, `focus` or click in a tab of that browser process within 2 s after that window
     came to the front (the same switch seen from both sides), or by a `tab_activate` within 2 s of a desktop tab
     switch in that window. If the activation arrives first and the caption still shows the previous tab, the
     collector can retry the activated tab on a title change, focus or click within the same 2 s. Stale or
     intermediate captions leave the activation pending. When UI Automation reads a tab-strip item as already
     selected after a click, the collector relies on the item's `selection_change` event to detect the switch.
     After Ctrl+W, the reorder hold also lets the collector link focus events after the title change when the
     activation is already buffered and the pair is unambiguous;

  and only while the window's title shows the tab's title: equal, or followed by one of Chromium's literal suffixes
  (`" - Google Chrome"`, `" - Microsoft Edge"` also with Edge's zero-width space, optionally after `" and 2 more pages"`
  / `"、他 2 ページ"`, and with several browser profiles after the profile's name: `" - Profile 1 - Microsoft Edge"`
  — one segment without `" - "`, at most 64 characters; no other tail). A profile segment is ambiguous on its own
  (`"Orders - Sato - Microsoft Edge"`: the page `"Orders"` in profile `Sato`, or the page `"Orders - Sato"`), so:
  an exact match wins (another reported tab of the browser titled `"Orders - Sato"` means the window shows that
  one); a profile is learned only from a fused click, and once a browser process has profiles, a link by weaker
  evidence needs one of them, and a window title without one is not linked. The profiles learned are forgotten when
  the last window of that browser process seen by the recorder is destroyed. A window keeps the profile segment it
  had when it was linked: a later title `"<tab title> - X - Microsoft Edge"` in a window linked without one is
  interpreted as the page title `"<tab title> - X"`, so the link is unavailable. A title mismatch suspends the
  link for up to 5 s while the linked tab reports a new matching title. A return to the old title drops the link.
  An AI chat tab, recorded with the site's name outside the value window, is compared with the AI tab titles in the
  window title (and the page's root name) replaced by the site's name.

  The collector invalidates the link on a desktop foreground event, a tab-switch shortcut, a tab-strip selection
  change or a click on an unselected tab-strip item,
  a desktop title-change event that still shows the same reported page title, or an activation or top-level
  navigation for a different tab in the foreground browser process. Window destruction and `tab_leave` also drop
  links. The service worker remembers the front tab from active page events as well as activations, and sends
  `tab_leave` when it leaves the front, closes, or starts loading a site outside the allowlist. The leave carries
  only the reported tab ID and time and is used internally. While paused, activations still update the remembered
  front tab without sending events. Without a confirmed link to the current tab, UI
  Automation web elements keep their window reference and original identity, including when they have a prior
  alias. A fused click carries both observations and can still establish an alias.
* **Which page.** The UI Automation element's page `Document` must be named exactly like the tab's title (both
  redacted alike) — DevTools, side panels and other pages are not.
* **Which document, at which time.** Per tab the recorder keeps the DOM elements of the last 5 top-level documents
  the probe reported, each with the time span it was shown (from its first event to the next document's or the next
  `navigate`). A UI Automation event is compared only with the document the tab showed at the event's time — so a
  page reported a moment later (events reach the pipeline out of order) cannot be matched with an earlier UI Automation
  event, and a UI Automation event less than 2 s before the tab's next document started is not matched by id at all
  (around a page change it may show either page). Elements of iframes are not kept for matching.
* **The rules that decide**, strongest first:
  1. a click fused from the hook and the page whose descriptions agree: the same control type, and names both empty
     or equal (the page's label-only name); never a `Document`, `Pane` or `Window`, nor an unnamed `Group`. This also
     holds for a click inside an iframe (both sides reported the very same click);
  2. the same AutomationId (= the stable DOM id) and control type, unique among the document's known elements, and the
     page said the id is unique in its document: every element description carries `idCount` (1, or 2 = two or
     more; `querySelectorAll('[id="…"]')` over the document and its open shadow roots, within 5 ms), and an element
     without it (an older extension, a failed query, the budget exceeded) or inside a shadow root (`inShadow`: its id
     is unique only there) is not matched by id. **Closed** shadow roots cannot be read by an extension: an id
     repeated inside one is not counted, so an element of the document whose id is also used inside a closed shadow
     root can still be counted unique. Such ids are rare (closed roots belong to self-contained widgets), but it is a
     known limit.

  A rule by the same page-relative path or name exists, but it needs UI Automation's own count of 1 as well, and
  browsers are not counted on the desktop: **in practice only rules 1 and 2 make aliases.**
* **Conflicts and re-creation.** A stronger rule replaces a weaker alias. One UI Automation ref matched to two DOM refs
  by rules of equal strength drops the alias, and both refs are never aliased again. A DOM ref is one DOM node (the
  extension numbers nodes, a `WeakMap` per document), so a second UI Automation ref for it by a rule at least as strong
  is Chromium re-creating its accessibility object for the same node: it joins the aliases (both are listed). When the
  alias table is full (20,000), no new aliases are made.
* **Canonical ref.** The DOM ref wins. From the moment the match is known, events of either side carry it; the UI
  Automation ref is kept internally as an ancestor ref, so an `invoke` UI Automation reports for the clicked button is
  `causeConfidence: sameElement`, and the element table lists it under the DOM entry's `aliases` (the entry is saved
  again when its aliases change). Events written before the match may still carry the UI Automation ref; exports and
  context packs map it to the canonical ref with the element table.
* Fusion, `causedBy`, `target.enabledAt`, lineage and the context pack all read the canonical ref (the stage runs before
  the privacy filter, the lineage linker and the encoder). Names are compared only as the privacy rules keep them
  outside the value window: a name taken from page content is never used to match.

### Fusion with the desktop sources

One physical mouse click is seen twice: by the input hook (button down, element via UI Automation) and by the page
(`click`). The fusion stage merges them: an input from `Browser` and an input from another source with the same verb
(`click` and `double_click` match each other; the hook's verb is kept), in the same process (the browser's main
process owns the window under the pointer), within the 300 ms window, become one event with `source`
`["Browser", "Input"]`. When several are pending (page clicks arrive in batches), the one closest in time is taken,
the oldest on a tie. Input facts are otherwise never merged. Fusion needs the browser's pid: when the host could not
find the browser process (pid 0), page clicks stay separate from the hook's. The browser's description
wins (it names the DOM element that was clicked; UI Automation's `ElementFromPoint` on web content is slower and
coarser); when both descriptions agree, the UI Automation ref becomes an alias of the page's ([One element
identity](#one-element-identity)), so the `invoke` that UI Automation reports for the same button carries the page's
ref and counts as `sameElement`. The
page's replay facts (`uniqueness`, `target`) win over the hook's. The page's `click` time is the `pointerdown` time, which is what
the hook records too.

Other facts stay separate events when both sides report them (a UI Automation `focus` and a DOM `focus` are two
reports), but once the elements are matched they carry the same ref; Chromium's own accessibility events are mostly
filtered as noise already.

### Clock and ordering

The content script stamps each event with the wall clock at the moment of the DOM event
(`Date.now() - (performance.now() - event.timeStamp)`; not `performance.timeOrigin`, which drifts from the wall clock
in long-lived tabs and across sleep). The recorder uses the system clock as well, so the two agree to a few
milliseconds. The recorder clamps: a time in the future becomes "now", a time more than 10 s in the past (a stalled
tab, a changed system clock) becomes "now" too, and is marked `partialReason: browser_clock`. The first `navigate`
of a content script is dated when the page was shown (navigation timing), not when the script attached (it runs at
`document_idle`, or seconds later when injected into an open tab); a page older than 10 s was there before observation
started and gets the attach time.

The first event after a quiet period leaves the service worker at once; only bursts are batched (250 ms). The
pipeline's reorder hold (1.5 s) writes events in event-time order with the desktop events, so a click is written
before the alert it caused. A hook click in a browser process with a connected host is held up to 3 s for the page's
report of the same click (a tab's first events can arrive late), and the events after it wait for it, so the two
reports still fuse and nothing is written ahead of the click.

## Security

* **Who may talk to the host:** the host manifest's `allowed_origins` lists only the ids given to
  `truestep-record browser install` (`--dev`: the unpacked development extension, whose fixed public `key` gives it the id
  `ckcakckinlmhlnhmdoeehhnlnoifjmap`; `--extension-id`: e.g. a store build). The browser enforces the list, and the
  host checks its caller's origin against the registered manifests again and exits otherwise.
* **Who may talk to the recorder:** the pipe admits the current user only (`PipeOptions.CurrentUserOnly` on both
  ends: the ACL on the server, the owner check on the client). Another user's process can neither connect nor pose as
  the recorder. On Windows the recorder also checks the client process (`GetNamedPipeClientProcessId`): its image
  must be a host executable named in the installed manifests — the ones the browsers' registry keys point at (as the
  host checks; when Chrome and Edge point at different manifests, either is accepted), else
  `<data dir>\browser\com.truestep.record.browser.json` — and
  the hello must name an extension id that manifest allows; other clients are disconnected and counted
  (`hosts refused` in `source_health`).
* **One recorder per user on the pipe:** the recorder creates the pipe with `FirstPipeInstance` and always keeps a
  listening instance, so a second recorder of the same user (another data directory) cannot share the name and
  receive some of the browser's connections; its `Browser` source reports `Unavailable` ("browser pipe in use").
* **One way:** the host and the recorder never send anything that makes the extension act. The extension has no
  code path that clicks, types, focuses, navigates, submits or modifies the DOM; a test greps the content script's
  sources for such calls.
* **The AI hash key:** the policy carries a purpose-bound hash key for AI chats (`hashKey`, see [AI chats](#ai-chats)),
  only to the top frame of a page on an AI chat site with an adapter (no other page or frame), imported there as a
  non-extractable WebCrypto key right away; the base64 text is not kept in the page, and it is never part of the
  extension's status (options page, `storage.session`). The service worker holds it in memory only. It is derived from the
  installation key and cannot reproduce the installation's value hashes.
* **No remote code:** everything is bundled; the extension's CSP is the MV3 default (`script-src 'self'`), and it
  makes no network requests.
* **Validation on every hop:** the host checks the framing and size and relays nothing but objects with a known
  `type`; the recorder accepts known verbs only, caps every string, and runs the full privacy filter.
* **Incognito:** `"incognito": "not_allowed"` — the extension does not run in private windows.

## Performance

* Content script: capture-phase listeners (`click`, `pointerdown`, `submit`, `change`, `focusin`) that only describe
  the target (O(depth) parent walk, at most 6 path steps); one `MutationObserver` whose callback only looks at added
  nodes and at the attributes `role`, `aria-invalid`, `aria-live`, `hidden`, `aria-hidden` (attribute filter). Text
  changes (`characterData`) are observed only once the page has a live region, and until then no `closest()` runs per
  mutation. No full-document query per mutation. Expected memory well under 5 MB per tab.
* Rate limits: per tab 20 events/s (burst 40), total 50 events/s; excess is dropped and counted (shown in the options
  page and reported to the recorder as `source_health` detail).
* Batching: the service worker sends every 250 ms or at 50 events.
* The recorder side runs on the thread pool, one task per browser connection; it only parses, maps and enqueues.
* `source_health` of `Browser` reports the connections, events, rejected events (origin not allowed, malformed),
  what was dropped in the browser (rate limit), in the host (no recorder) and in the channel, and AI chat sites whose
  page the adapter did not understand (`ai adapter: chatgpt.com unrecognised`).
 Without allowed sites the
  source is `Disabled` (it still listens, so the extension can show that a recorder runs).

## Install

```text
truestep-record browser install   [--host <path to truestep-record-browser-host.exe>] [--dev] [--extension-id <id>]...
truestep-record browser uninstall
truestep-record browser status
```

* `install` writes the host manifest `com.truestep.record.browser.json` to `<data dir>\browser\` and registers it for both
  browsers under the current user:
  `HKCU\Software\Google\Chrome\NativeMessagingHosts\com.truestep.record.browser` and
  `HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.truestep.record.browser` (default value = manifest path). No
  administrator rights. The host path defaults to `truestep-record-browser-host.exe` next to `truestep-record.exe`. At least one
  extension is required: `--dev` for the unpacked development extension, `--extension-id` for others.
* Load the extension: `cd browser-extension && npm ci && npm run build`, then *Extensions → Developer mode → Load
  unpacked* → `browser-extension/dist`. Open the extension's options page and press *Grant access* after allowing
  domains in truestep-record. When the running recorder stops allowing a domain, the extension gives its access back (it
  remembers the recorder's last domains in its local storage, so this also works after the service worker or the
  browser restarted).
* `status` shows whether the keys and the manifest are in place, which host path and extension ids they name, and
  whether a recorder is listening on the pipe (it sends `{"type":"probe"}`, which the recorder answers without counting
  it as a refused host).
* UI Automation sees the same page from outside: in `chrome.exe` / `msedge.exe` an element's AutomationId is its DOM
  id, so the desktop sources apply the probe's stable-id rule too (`o48213` or `row-48213` are dropped, in events,
  element paths and the element table).
* Publishing to the Chrome Web Store / Edge Add-ons is out of scope.

## Development

```sh
cd browser-extension
npm ci
npm run build      # esbuild → dist/ (manifest, service worker, content script, options page)
npm test           # node:test (+ jsdom for describing elements)
npm run typecheck
```

The C# parts (`Truestep.Record.Browser`: framing, policy, domain matching, URL reduction; `Truestep.Record.BrowserHost`; the
recorder's `BrowserSource`) are tested on Linux with a real named pipe (Unix domain socket under .NET).
