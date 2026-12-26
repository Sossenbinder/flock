// Network figures of the fleet (docs/architecture.md decisions 34 to 42), shared by the fleet cards and the run view: where a
// machine got its code, NuGet packages and browsers (the client or a peer), how much and how fast, and its cluster
// traffic. All from events the run already writes and the counters flock fleet traffic reads.

import { esc, fmtBytes, fmtDur } from "./util.js";

const seconds = (s) => (s == null ? "" : s < 10 ? `${Number(s).toFixed(1)}s` : fmtDur(s));

/** Bytes per second, short: "4.1 MB/s". */
export function fmtRate(bps) {
  if (bps == null) return "";
  if (bps < 1000) return `${Math.round(bps)} B/s`;
  if (bps < 1e6) return `${(bps / 1e3).toFixed(bps < 1e4 ? 1 : 0)} kB/s`;
  if (bps < 1e9) return `${(bps / 1e6).toFixed(bps < 1e7 ? 1 : 0)} MB/s`;
  return `${(bps / 1e9).toFixed(2)} GB/s`;
}

/** One chip per source: "client 31 KiB", "agent-1 4.6 MiB" (peers marked). */
export function sourceChips(sources) {
  return (sources || []).map((s) => {
    const peer = s.from !== "client";
    const what = s.what ? `${s.what.split("/").pop()} ` : "";
    return `<span class="chip ${peer ? "peer" : "client"}" title="${esc(`${s.what ? `${s.what}: ` : ""}${fmtBytes(s.bytes)} from ${peer ? `peer ${s.from}` : "the client (this machine)"}${s.seconds != null ? ` in ${seconds(s.seconds)}` : ""}`)}">${esc(what)}${peer ? "⇄ " : "↓ "}${esc(s.from)} ${esc(fmtBytes(s.bytes))}</span>`;
  }).join("");
}

/** Code: total, per source, time. Older runs (before sources) say total and the peers' share. */
export function codeHtml(t) {
  if (!t) return "";
  if (t.bytes === 0) return `<span class="faint">up to date (nothing sent)</span>`;
  const time = t.seconds != null ? ` <span class="faint">in ${esc(seconds(t.seconds))}</span>` : "";
  if (t.sources?.length) return `<span class="chips">${sourceChips(t.sources)}</span>${time}`;
  const peers = t.peerBytes ? ` <span class="faint">(${esc(fmtBytes(t.peerBytes))} from peers)</span>` : "";
  return `${esc(t.bytes != null ? fmtBytes(t.bytes) : "code")}${peers}${time}`;
}

/** NuGet: what came from a peer, and what restore downloaded from the internet. */
export function nugetHtml(n) {
  if (!n) return "";
  const parts = [];
  if (n.peerBytes) parts.push(`<span class="chip peer" title="${esc(`copied from peer ${n.peer}`)}">⇄ ${esc(n.peer ?? "peer")} ${esc(fmtBytes(n.peerBytes))}</span>${n.peerSeconds != null ? ` <span class="faint">in ${esc(seconds(n.peerSeconds))}</span>` : ""}`);
  if (n.downloaded) parts.push(`<span class="chip" title="restore downloaded these from the package feeds">↓ feeds ${esc(fmtBytes(n.downloaded))}</span>`);
  return parts.length ? parts.join(" ") : `<span class="faint">nothing new (all packages there)</span>`;
}

export function browsersHtml(sources) {
  return sources?.length ? `<span class="chips">${sourceChips(sources)}</span>` : "";
}

/** Cluster traffic of one run: sent and received. */
export function trafficHtml(t) {
  if (!t) return "";
  return `↑ ${esc(fmtBytes(t.sent))} · ↓ ${esc(fmtBytes(t.received))}${t.messages ? ` <span class="faint">(${t.messages} messages)</span>` : ""}`;
}

/** Rates newer than 20 s: an older one is no "now" (the machine stopped answering, or nobody sampled). */
export function freshRates(rates) {
  const last = rates?.[rates.length - 1];
  return last && Date.now() - Date.parse(last.at) < 20_000 ? rates : [];
}

/** The newest rate, as "↑ 12 kB/s ↓ 4.1 MB/s"; nothing when it is stale. */
export function rateHtml(rates) {
  const r = freshRates(rates).at(-1);
  return r ? `<span class="rate">↑ ${esc(fmtRate(r.sent))} <span class="faint">·</span> ↓ ${esc(fmtRate(r.received))}</span>` : "";
}

export function wakeHtml(w, wakeOnRun) {
  if (!w) return "";
  return `<span class="mono">${esc(w.mac)}</span> <span class="faint">via ${esc(w.broadcast ?? "255.255.255.255")}${wakeOnRun ? " · woken by flock test when offline" : " · flock fleet wake (wakeOnRun off)"}</span>`;
}
