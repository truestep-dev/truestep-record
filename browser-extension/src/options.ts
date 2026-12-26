// Options page: status, allowed web sites (from the recorder), "Grant access", local pause. It shows only what the
// service worker reports and asks for host permissions with a user gesture.

interface Status {
  connected: boolean;
  recorder: boolean;
  host: string | null;
  policy: { domains: string[]; paused: boolean; values: boolean; valuesUntil: number | null; dialogs: boolean };
  granted: string[];
  missing: string[];
  localPause: boolean;
  sent: number;
  dropped: { rateLimit: number; noHost: number; host: number };
  ai?: Record<string, string>;
  lastError: string | null;
}

const $ = (id: string) => document.getElementById(id)!;

function text(id: string, value: string): void {
  $(id).textContent = value;
}

let last: Status | undefined;

async function refresh(): Promise<void> {
  const s = (await chrome.runtime.sendMessage({ type: 'status' })) as Status | undefined;
  if (!s) return;
  last = s;
  text('host', s.connected ? `connected${s.host ? ` (host ${s.host})` : ''}` : `not connected${s.lastError ? ` — ${s.lastError}` : ''}`);
  text('recorder', s.recorder ? (s.policy.paused ? 'running, paused' : 'running') : 'not running — nothing is observed');
  const list = $('domains');
  list.replaceChildren(
    ...(s.policy.domains.length === 0
      ? [Object.assign(document.createElement('li'), { textContent: 'none (allow web sites in truestep-record: --allow-domain or the tray settings)' })]
      : s.policy.domains.map((d) => {
          const li = document.createElement('li');
          const ok = s.granted.includes(`*://${d}/*`);
          li.textContent = `${d} — ${ok ? 'access granted' : 'access not granted'}`;
          return li;
        })),
  );
  ($('grant') as HTMLButtonElement).disabled = s.missing.length === 0;
  ($('pause') as HTMLInputElement).checked = s.localPause;
  text('values', s.policy.values && s.policy.valuesUntil ? `on until ${new Date(s.policy.valuesUntil).toLocaleTimeString()}` : 'off (facts and roles only)');
  text('dialogs', s.policy.dialogs ? 'on' : 'off');
  const ai = Object.entries(s.ai ?? {});
  text('ai', ai.length === 0 ? 'no AI chat site seen' : ai.map(([host, state]) => `${host}: ${state === 'ok' ? 'recognised' : state === 'partial' ? 'partly recognised (turns not found)' : 'ai adapter: unrecognised (no AI facts recorded)'}`).join('; '));
  text('counts', `${s.sent} sent; dropped: ${s.dropped.rateLimit} (rate limit), ${s.dropped.noHost} (no host), ${s.dropped.host} (no recorder)`);
}

// permissions.request needs the user gesture: it is called synchronously in the click handler, from the status last
// shown (a message round-trip first would lose the gesture).
$('grant').addEventListener('click', () => {
  const missing = last?.missing ?? [];
  if (missing.length === 0) return;
  chrome.permissions
    .request({ origins: missing })
    .catch(() => false)
    .then(() => chrome.runtime.sendMessage({ type: 'apply' }))
    .then(refresh, refresh);
});

$('pause').addEventListener('change', async (e) => {
  await chrome.storage.local.set({ paused: (e.target as HTMLInputElement).checked });
  setTimeout(refresh, 300);
});

void refresh();
setInterval(refresh, 2000);
