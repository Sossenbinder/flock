// Shared helpers of the flock ui modules: formatting, fetch, copy, small SVG charts.

export const $ = (id) => document.getElementById(id);
export const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
export const narrow = window.matchMedia("(max-width: 760px)");
export const plural = (n, word) => `${n} ${word}${n === 1 ? "" : "s"}`;

export function fmtDur(sec) {
  if (sec == null || !isFinite(sec)) return "";
  sec = Math.max(0, sec);
  if (sec < 60) return `${Math.floor(sec)}s`;
  const m = Math.floor(sec / 60), s = Math.floor(sec % 60);
  if (m < 60) return `${m}m ${String(s).padStart(2, "0")}s`;
  return `${Math.floor(m / 60)}h ${String(m % 60).padStart(2, "0")}m`;
}

export function fmtClock(sec) {
  sec = Math.max(0, Math.floor(sec));
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
  const mm = String(m).padStart(h ? 2 : 1, "0"), ss = String(s).padStart(2, "0");
  return h ? `${h}:${mm}:${ss}` : `${mm}:${ss}`;
}

export const fmtTime = (ts) => new Date(ts).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
export const fmtHm = (ts) => new Date(ts).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });

export function fmtAgo(ts) {
  const d = (Date.now() - Date.parse(ts)) / 1000;
  if (d < 10) return "just now";
  if (d < 60) return `${Math.floor(d)}s ago`;
  if (d < 3600) return `${Math.floor(d / 60)}m ago`;
  if (d < 86400) return `${Math.floor(d / 3600)}h ago`;
  return new Date(ts).toLocaleDateString([], { month: "short", day: "numeric" });
}

export function fmtDay(ts) {
  return new Date(ts).toLocaleString([], { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
}

export function fmtBytes(b) {
  if (b == null) return "";
  return b < 1024 ? `${b} B` : b < 1024 * 1024 ? `${(b / 1024).toFixed(1)} KiB` : b < 1024 ** 3 ? `${(b / 1024 / 1024).toFixed(1)} MiB` : `${(b / 1024 ** 3).toFixed(2)} GiB`;
}

export const pct = (x) => `${Math.round(100 * (x ?? 0))}%`;

export async function getJson(url) {
  let r;
  try { r = await fetch(url); } catch { r = null; }
  // The page would otherwise go on counting seconds of a run it no longer hears about.
  document.body.classList.toggle("offline", !r);
  if (!r) throw new Error("flock ui is not answering");
  const body = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(body.error || r.statusText);
  return body;
}

/** A POST the server accepts as an action (it refuses requests without the header: no cross-site forms). */
export async function postJson(url, body = {}) {
  const r = await fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-Flock-Action": "1" },
    body: JSON.stringify(body),
  });
  const data = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(data.error || r.statusText);
  return data;
}

/** A command box with a Copy button (data-copy holds the text). */
export function copyBox(text, label = "Copy") {
  return `<span class="copy"><code title="${esc(text)}">${esc(text)}</code><button type="button" data-copy="${esc(text)}">${esc(label)}</button></span>`;
}

export async function copyText(text) {
  try {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch { /* fall back below */ }
  // http on a LAN address is no secure context: the old way still works there.
  const ta = document.createElement("textarea");
  ta.value = text;
  ta.setAttribute("readonly", "");
  ta.style.position = "fixed";
  ta.style.opacity = "0";
  document.body.appendChild(ta);
  ta.select();
  let ok = false;
  try { ok = document.execCommand("copy"); } catch { ok = false; }
  ta.remove();
  return ok;
}

let toastTimer = 0;
export function toast(text, { error = false, ms = 3500 } = {}) {
  const el = $("toast");
  el.textContent = text;
  el.classList.toggle("error", error);
  el.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { el.hidden = true; }, ms);
}

/**
 * A sparkline of values in [0, max]: an area and a line, no axes. points: numbers, oldest first.
 */
export function sparkline(points, { w = 140, h = 28, max = 1, cls = "" } = {}) {
  if (!points.length) return `<svg class="spark ${cls}" width="${w}" height="${h}" viewBox="0 0 ${w} ${h}" aria-hidden="true"><line class="base" x1="0" y1="${h - 0.5}" x2="${w}" y2="${h - 0.5}"/></svg>`;
  const pts = points.length === 1 ? [points[0], points[0]] : points;
  const step = w / (pts.length - 1);
  const y = (v) => (h - 1) - Math.max(0, Math.min(1, v / max)) * (h - 3);
  const line = pts.map((v, i) => `${(i * step).toFixed(1)},${y(v).toFixed(1)}`).join(" ");
  return `<svg class="spark ${cls}" width="${w}" height="${h}" viewBox="0 0 ${w} ${h}" preserveAspectRatio="none" aria-hidden="true">
    <polygon class="area" points="0,${h} ${line} ${w},${h}"/><polyline class="line" points="${line}"/></svg>`;
}

/** Tick values (seconds) for an axis of span seconds: at most about 8. */
export function tickValues(span) {
  const steps = [5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200];
  const step = steps.find((s) => span / s <= 8) ?? 7200;
  const out = [];
  for (let s = 0; s <= span; s += step) out.push(s);
  return out;
}

/** One word for a POSIX shell (as the server's UiActions.ShellQuote). */
export function shellQuote(a) {
  return /^[A-Za-z0-9_\-./=:,+@%]+$/.test(a) ? a : `'${a.replace(/'/g, "'\\''")}'`;
}

export function projectName(path) {
  return (path || "").split("/").pop().replace(/\.csproj$/, "");
}
