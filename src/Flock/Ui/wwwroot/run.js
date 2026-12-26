// The runs page: the run list (rail) and one run, live from /api/runs/{id}/stream. Events are folded into a model;
// each part of the page is re-rendered from it, and written to the DOM only when its HTML changed (open <details>,
// focus and text selection in the failures panel survive the once-a-second refresh).

import { S, hooks } from "./state.js";
import {
  $, esc, narrow, plural, fmtDur, fmtClock, fmtTime, fmtHm, fmtAgo, fmtBytes, getJson, postJson, copyBox, toast,
  sparkline, tickValues, projectName, pct,
} from "./util.js";
import { codeHtml, nugetHtml, browsersHtml, trafficHtml, rateHtml, fmtRate, freshRates } from "./net.js";

// ------------------------------------------------------------------ model

export function newModel(id) {
  return {
    id, info: null, start: null, end: null, finished: null,
    hosts: new Map(),     // name -> { name, ssh, slots, status, reason, builds: [], samples: [] }
    shards: new Map(),    // id -> { id, project, estimatedSeconds }
    attempts: new Map(),  // "shard#n" -> { shard, attempt, host, slot, start, end, state, retried, ... }
    queue: new Map(),     // "shard#n" -> { shard, attempt, retriedTests }
    retryScope: new Map(), // "shard#n" -> fully qualified names a partial retry runs (shardRetried)
    caughtUp: false,
  };
}

const key = (shard, attempt) => `${shard}#${attempt}`;

function host(m, name) {
  let h = m.hosts.get(name);
  if (!h) m.hosts.set(name, h = { name, slots: 1, status: "pending", builds: [], samples: [] });
  return h;
}

export function apply(m, e) {
  const t = Date.parse(e.ts);
  switch (e.type) {
    case "runStarted":
      m.info = e;
      m.start = t;
      for (const h of e.hosts || []) Object.assign(host(m, h.name), { ssh: h.ssh, slots: h.slots });
      for (const s of e.shards || []) m.shards.set(s.id, s);
      break;
    case "hostJoined":
      Object.assign(host(m, e.host), { status: "joined", slots: e.slots ?? host(m, e.host).slots, reason: e.reason, fleet: m.info?.mode === "fleet" });
      break;
    case "machineStatus": {
      const h = host(m, e.host);
      h.machine = { cpus: e.cpus, load: e.cpuLoad, free: e.memoryAvailableMb, total: e.memoryTotalMb, busy: e.busySlots, version: e.version, online: e.online };
      h.samples.push({ t, cpu: e.cpuLoad ?? 0, mem: e.memoryTotalMb ? 1 - e.memoryAvailableMb / e.memoryTotalMb : 0 });
      if (h.samples.length > 240) h.samples.shift();
      break;
    }
    case "codeTransferred":
      host(m, e.host).transfer = { bytes: e.bytes, seconds: e.durationSeconds, peerBytes: e.peerBytes, sources: e.sources };
      break;
    // Fleet networking: NuGet from a peer, cluster traffic of the run.
    case "prepareStats":
      host(m, e.host).nuget = {
        downloaded: e.nugetBytes, peerBytes: e.nugetPeerBytes, peer: e.nugetPeer, peerSeconds: e.nugetPeerSeconds,
        contentSeconds: e.contentSeconds, worktreeSeconds: e.worktreeSeconds, filesWritten: e.filesWritten, bytesWritten: e.bytes,
      };
      if (e.images?.length) host(m, e.host).images = [...(host(m, e.host).images || []), ...e.images];
      break;
    case "networkStats":
      if (m.hosts.has(e.host)) host(m, e.host).traffic = { sent: e.sentBytes, received: e.receivedBytes, messages: e.messages };
      break;
    case "coordinatorActivated":
      for (const h of m.hosts.values()) h.coordinator = false;
      host(m, e.host).coordinator = true;
      m.coordinator = e.host;
      break;
    case "runCancelled":
      m.cancelReason = e.reason;
      break;
    case "hostSkipped":
      Object.assign(host(m, e.host), { status: "skipped", reason: e.reason });
      break;
    case "toolsInstalled": {
      const h = host(m, e.host);
      h.reason = `${h.reason ? `${h.reason}; ` : ""}${e.reason}`;
      if (e.sources?.length) h.browsers = [...(h.browsers || []), ...e.sources];
      break;
    }
    case "hostDropped": {
      const h = host(m, e.host);
      Object.assign(h, { status: "dropped", reason: e.reason });
      for (const b of h.builds) if (b.end == null) { b.end = t; b.state = "failed"; }
      break;
    }
    case "buildStarted":
      host(m, e.host).builds.push({ project: e.project, start: t, end: null, state: "running" });
      break;
    case "buildFinished":
    case "buildFailed": {
      const b = host(m, e.host).builds.findLast((x) => x.project === e.project && x.end == null);
      if (b) Object.assign(b, { end: t, state: e.type === "buildFinished" ? "passed" : "failed", error: e.error });
      break;
    }
    case "shardQueued":
      m.queue.set(key(e.shard, e.attempt), { shard: e.shard, attempt: e.attempt, retriedTests: m.retryScope.get(key(e.shard, e.attempt)) });
      break;
    case "shardStarted":
      m.queue.delete(key(e.shard, e.attempt));
      m.attempts.set(key(e.shard, e.attempt), {
        shard: e.shard, attempt: e.attempt, host: e.host, slot: e.slot ?? 0, start: t, end: null, state: "running",
        retriedTests: m.retryScope.get(key(e.shard, e.attempt)),
      });
      break;
    case "shardFinished":
    case "shardTimedOut": {
      const a = m.attempts.get(key(e.shard, e.attempt))
        ?? { shard: e.shard, attempt: e.attempt, host: e.host, slot: e.slot ?? 0, start: t - (e.durationSeconds || 0) * 1000 };
      Object.assign(a, {
        end: t, state: e.outcome || (e.type === "shardTimedOut" ? "timedOut" : "failed"),
        passed: e.passed, failed: e.failed, skipped: e.skipped, duration: e.durationSeconds, exitCode: e.exitCode, error: e.error,
        flaky: e.flaky ?? [], retriedTests: e.retriedTests ?? a.retriedTests,
      });
      m.attempts.set(key(e.shard, e.attempt), a);
      break;
    }
    case "shardRetried": {
      const prev = m.attempts.get(key(e.shard, e.attempt - 1));
      if (prev) prev.retried = true;
      if (e.retriedTests) m.retryScope.set(key(e.shard, e.attempt), e.retriedTests);
      break;
    }
    case "envStarting":
      host(m, e.host).env = { state: "starting", key: e.envKey };
      break;
    case "envPurged":
      host(m, e.host).purged = { keys: e.previousEnvKeys || [], containers: e.containers || [], volumes: e.volumes || [] };
      break;
    case "envReused":
    case "envReady":
      host(m, e.host).env = { state: "warm", key: e.envKey, url: e.dashboardUrl, reused: e.type === "envReused", seconds: e.durationSeconds, uptime: e.uptimeSeconds };
      break;
    case "envFailed":
      host(m, e.host).env = { state: "failed", key: e.envKey, error: e.error };
      break;
    case "runFinished":
      m.finished = e;
      m.end = t;
      m.queue.clear();
      for (const a of m.attempts.values()) if (a.end == null) { a.end = t; a.state = "cancelled"; }
      break;
  }
}

/** Latest attempt per shard: the one that decides the shard's result. */
function finalAttempts(m) {
  const last = new Map();
  for (const a of m.attempts.values()) {
    const cur = last.get(a.shard);
    if (!cur || a.attempt > cur.attempt) last.set(a.shard, a);
  }
  return last;
}

export function totals(m) {
  const t = { passed: 0, failed: 0, skipped: 0, flaky: 0, shardsPassed: 0, shardsFlaky: 0, shardsFailed: 0, shardsRunning: 0, retries: 0, flakyTests: [] };
  for (const a of m.attempts.values()) if (a.retried) t.retries++;
  for (const a of finalAttempts(m).values()) {
    if (a.state === "running") { t.shardsRunning++; continue; }
    t.passed += a.passed || 0;
    t.failed += a.failed || 0;
    t.skipped += a.skipped || 0;
    t.flaky += a.flaky?.length || 0;
    for (const name of a.flaky || []) t.flakyTests.push({ name, shard: a.shard, host: a.host });
    if (a.retried) continue; // its retry is queued; not decided yet
    if (a.state === "passed") { if (a.flaky?.length) t.shardsFlaky++; else t.shardsPassed++; }
    else if (a.state !== "cancelled") t.shardsFailed++; // stopped with the run, not failed
  }
  return t;
}

const blockState = (a) => (a.state === "hostLost" ? "lost" : a.retried ? "retried" : a.state === "passed" && a.flaky?.length ? "flaky" : a.state);
const clickable = (a) => a.end != null && ["failed", "timedOut", "retried"].includes(blockState(a));

export function runState(m) {
  if (m.finished) return m.finished.outcome || "failed";
  const listed = [...S.runs.active, ...S.runs.recent].find((r) => r.runId === m.id);
  if (listed) return listed.state;
  // The stream ended without runFinished: its flock process is gone (an older run than the list shows).
  return m.ended ? "interrupted" : "running";
}

// ------------------------------------------------------------------ forecast

/**
 * When the run will end: the running attempts finish after their estimate (the plan's estimatedSeconds, made from
 * class timings), the queued ones go longest first to the slot that frees up first. Estimates are scaled by how this
 * run's finished shards compared with theirs. Returns null without estimates or slots.
 */
export function forecast(m, now) {
  if (m.finished || !m.info) return null;
  const slots = [];
  for (const h of m.hosts.values()) {
    if (h.status !== "joined") continue;
    for (let s = 0; s < Math.max(1, h.slots); s++) slots.push({ host: h.name, slot: s, free: now });
  }
  if (!slots.length) return null;

  const known = [...m.shards.values()].map((s) => s.estimatedSeconds).filter((x) => x > 0).sort((a, b) => a - b);
  const fallback = known.length ? known[Math.floor(known.length / 2)] : null;
  let estSum = 0, actSum = 0;
  for (const a of m.attempts.values()) {
    const est = m.shards.get(a.shard)?.estimatedSeconds;
    if (a.state === "passed" && !a.retriedTests && a.duration > 0 && est > 0) { estSum += est; actSum += a.duration; }
  }
  const scale = estSum > 0 ? Math.min(3, Math.max(0.4, actSum / estSum)) : 1;
  let guessed = false;

  const estimate = (shard, attempt, retriedTests) => {
    let est = m.shards.get(shard)?.estimatedSeconds;
    if (!(est > 0)) { est = fallback; guessed = true; }
    if (est == null) return null;
    if (retriedTests?.length) {
      // A partial retry runs only the failed tests: its share of the previous attempt's tests.
      const prev = m.attempts.get(key(shard, attempt - 1));
      const all = (prev?.passed ?? 0) + (prev?.failed ?? 0) + (prev?.skipped ?? 0);
      est *= all > 0 ? Math.min(1, Math.max(0.05, retriedTests.length / all)) : 0.3;
    }
    return est * scale;
  };

  let running = 0;
  for (const a of m.attempts.values()) {
    if (a.state !== "running") continue;
    running++;
    const est = estimate(a.shard, a.attempt, a.retriedTests);
    if (est == null) return null;
    const slot = slots.find((s) => s.host === a.host && s.slot === a.slot) ?? slots.find((s) => s.host === a.host);
    const left = Math.max(est - (now - a.start) / 1000, Math.min(est * 0.1, 30) + 2);
    if (slot) slot.free = Math.max(slot.free, now + left * 1000);
    a.expected = est;
    a.expectedEnd = now + left * 1000;
  }
  const queued = [...m.queue.values()].map((q) => ({ ...q, est: estimate(q.shard, q.attempt, q.retriedTests) }));
  if (queued.some((q) => q.est == null)) return null;
  if (!running && !queued.length) return null;
  // Still building: the builds' time is not in the estimates.
  if (!m.attempts.size) guessed = true;
  queued.sort((p, q) => q.est - p.est);
  const planned = [];
  for (const q of queued) {
    const slot = slots.reduce((best, s) => (s.free < best.free ? s : best));
    planned.push({ ...q, host: slot.host, slot: slot.slot, start: slot.free, end: slot.free + q.est * 1000 });
    slot.free += q.est * 1000;
  }
  const end = Math.max(...slots.map((s) => s.free));
  return { end, left: (end - now) / 1000, planned, scale, guessed };
}

// ------------------------------------------------------------------ run list

let loadingRuns = false;

export async function loadRuns() {
  if (loadingRuns) return;
  loadingRuns = true;
  try {
    S.runs = await getJson("/api/runs");
  } catch {
    return;
  } finally {
    loadingRuns = false;
  }
  if (S.follow && S.route === "runs") {
    const want = S.runs.active[0]?.runId ?? (S.selected ? null : S.runs.recent[0]?.runId);
    if (want && want !== S.selected) select(want, { push: false, keepFollow: true });
  }
  renderLivePill();
  if (S.route === "runs") renderRail();
}

function renderLivePill() {
  const pill = $("live-pill");
  const n = S.runs.active.length;
  pill.hidden = n === 0;
  if (n) {
    pill.innerHTML = `<span class="dot running"></span>${n === 1 ? "1 running" : `${n} running`}`;
    pill.href = `/runs/${encodeURIComponent(S.runs.active[0].runId)}`;
    pill.dataset.nav = pill.getAttribute("href");
  }
}

function renderRail() {
  const rail = $("rail");
  if (!rail) return;
  const item = (listed) => {
    const r = withLiveCounts(listed);
    const done = r.shardsPassed + r.shardsFailed;
    const sub = r.state === "running"
      ? `${done}/${r.shardsTotal} shards done${r.shardsRunning ? ` · ${r.shardsRunning} running` : ""}`
      : `${r.shardsPassed}/${r.shardsTotal} shards passed${r.shardsFailed ? ` · ${r.shardsFailed} failed` : ""}`;
    return `<button class="run-item" type="button" data-run="${esc(r.runId)}" aria-current="${r.runId === S.selected}">
      <span class="dot ${esc(r.state)}" title="${esc(r.state)}"></span>
      <span class="title">${esc(r.repoName)} <span class="mono faint">${esc((r.commit || "").slice(0, 7))}</span></span>
      <span class="when">${r.state === "running" ? "running" : esc(fmtAgo(r.startedAt))}</span>
      <span class="sub">${esc(sub)}</span>
    </button>`;
  };
  const { active, recent } = S.runs;
  setHtml(rail,
    `<h2>Active</h2>${active.length ? active.map(item).join("") : `<div class="empty">No run in progress</div>`}` +
    `<h2>Recent</h2>${recent.length ? recent.map(item).join("") : `<div class="empty">No finished runs yet</div>`}` +
    `<h2><a href="/history" data-nav="/history">All runs →</a></h2>`);
}

/** The open run's list entry follows its event stream instead of the 3-second list poll. */
function withLiveCounts(r) {
  const m = S.model;
  if (!m?.info || r.runId !== m.id) return r;
  const t = totals(m);
  return { ...r, state: runState(m), shardsPassed: t.shardsPassed + t.shardsFlaky, shardsFailed: t.shardsFailed, shardsRunning: t.shardsRunning };
}

// ------------------------------------------------------------------ selection and streaming

export function select(id, { push = true, keepFollow = false } = {}) {
  if (!keepFollow) S.follow = false;
  if (push) history.pushState({}, "", `/runs/${encodeURIComponent(id)}`);
  S.route = "runs";
  document.body.classList.remove("show-runs");
  if (id === S.selected && S.model) { hooks.render(); return; }
  S.selected = id;
  S.failures = null;
  S.rates = null;
  closeDrawer();
  S.source?.close();
  S.model = newModel(id);
  hooks.render();

  const src = new EventSource(`/api/runs/${encodeURIComponent(id)}/stream`);
  S.source = src;
  const model = S.model;
  src.onmessage = (msg) => {
    try { apply(model, JSON.parse(msg.data)); } catch { return; }
    scheduleRender();
  };
  src.addEventListener("end", () => {
    src.close();
    model.caughtUp = true;
    model.ended = true;
    if (model.finished) loadRuns();
    // The rerun plan is written when the run ends.
    if (S.model === model) loadFailures(model, true);
    scheduleRender();
  });
  src.onerror = async () => {
    if (src.readyState !== EventSource.CLOSED) return;
    // The server answered with an error (no such run) instead of a stream.
    try {
      const r = await fetch(`/api/runs/${encodeURIComponent(id)}`, { method: "GET" });
      if (r.status === 404) model.missing = true;
    } catch { /* not answering: keep what we have */ }
    scheduleRender();
  };
}

let renderQueued = false;
export function scheduleRender() {
  if (renderQueued) return;
  renderQueued = true;
  requestAnimationFrame(() => { renderQueued = false; if (S.route === "runs") renderRunPage(); });
}

// ------------------------------------------------------------------ failures (from the TRX files, on the server)

let failuresTimer = 0;
function failureSignature(m) {
  // Changes whenever an attempt ends badly or a retry is queued: then the failed tests may have changed.
  let sig = "";
  for (const a of m.attempts.values()) if (a.end != null && a.state !== "passed") sig += `${a.shard}#${a.attempt}:${a.state}${a.retried ? "r" : ""};`;
  return sig + (m.finished ? "|end" : "");
}

function maybeLoadFailures(m) {
  const sig = failureSignature(m);
  if (!sig || sig === S.failures?.sig || m.loadingSig === sig) return;
  m.loadingSig = sig;
  clearTimeout(failuresTimer);
  failuresTimer = setTimeout(() => loadFailures(m), 300);
}

async function loadFailures(m, force = false) {
  const sig = failureSignature(m);
  if (!force && !sig) return;
  try {
    const data = await getJson(`/api/runs/${encodeURIComponent(m.id)}/failures`);
    if (S.model !== m) return;
    S.failures = { ...data, sig };
  } catch {
    if (S.model === m) S.failures = { tests: [], shards: [], retrying: [], sig, error: true };
  }
  m.loadingSig = null;
  scheduleRender();
}

// ------------------------------------------------------------------ the page

export function renderRunsShell(page) {
  page.innerHTML = `<div class="runs-layout">
      <aside class="rail" id="rail" aria-label="Runs"></aside>
      <main class="main" id="run-main">
        <div class="only-narrow" style="margin-bottom:10px"><button class="btn" type="button" id="open-runs">☰ Runs</button></div>
        <div id="run-head"></div>
        <div id="run-failures"></div>
        <div id="run-timeline"></div>
        <div id="run-network"></div>
        <div id="run-flaky"></div>
      </main>
    </div>`;
  renderRail();
  renderRunPage();
}

const lastHtml = new WeakMap();
function setHtml(el, html) {
  if (!el || lastHtml.get(el) === html) return;
  lastHtml.set(el, html);
  el.innerHTML = html;
}

export function renderRunPage() {
  if (!$("run-head")) return;
  renderRail();
  const m = S.model;
  if (!m) {
    setHtml($("run-head"), `<div class="placeholder"><p>No runs yet. Start one in a repository${S.config.actions ? `, here or with <b>Start run</b> above` : ""}, and this page follows it.</p>${copyBox("flock test")}</div>`);
    for (const id of ["run-failures", "run-timeline", "run-network", "run-flaky"]) setHtml($(id), "");
    document.title = "flock";
    return;
  }
  if (!m.info) {
    setHtml($("run-head"), m.missing
      ? `<div class="placeholder">This machine has no run <span class="mono">${esc(m.id)}</span>. A run is kept on the machine that started it.</div>`
      : `<div class="placeholder">Loading run <span class="mono">${esc(m.id)}</span>…</div>`);
    for (const id of ["run-failures", "run-timeline", "run-network", "run-flaky"]) setHtml($(id), "");
    return;
  }

  const now = Date.now();
  const st = runState(m);
  const live = st === "running";
  const end = m.end ?? (live ? now : lastActivity(m));
  const elapsed = (end - m.start) / 1000;
  const t = totals(m);
  const fc = live ? forecast(m, now) : null;
  maybeLoadFailures(m);
  document.title = `${live ? "▶ " : st === "failed" ? "✗ " : ""}${m.info.repoName} ${m.info.commit.slice(0, 7)} · flock`;

  for (const h of m.hosts.values()) h.live = live && m.info.mode === "fleet";
  setHtml($("run-head"), renderHead(m, st, live, elapsed, t, fc));
  setHtml($("run-failures"), renderFailures(m, live));
  const span = Math.max(elapsed, fc ? (fc.end - m.start) / 1000 : 0, 10);
  setHtml($("run-timeline"),
    renderQueue(m, fc) +
    `<div class="section-title">Timeline <span class="count">${esc(plural([...m.hosts.values()].filter((h) => h.status === "joined").length, "machine"))}</span>
      ${live && fc ? `<span class="right faint">dashed: forecast</span>` : ""}</div>` +
    (narrow.matches ? renderList(m, span, now) : `<div class="card">${renderTimeline(m, span, now, live, fc)}</div>`));
  setHtml($("run-network"), renderNetwork(m, live));
  if (live && m.info.mode === "fleet") pollRates();
  setHtml($("run-flaky"), renderFlaky(t));
}

function modeOf(m) {
  if (m.info.mode === "fleet") return "fleet";
  return (m.info.hosts || []).some((h) => h.ssh) ? "ssh" : "local";
}

function renderHead(m, st, live, elapsed, t, fc) {
  const total = m.shards.size;
  const done = t.shardsPassed + t.shardsFlaky + t.shardsFailed;
  const w = (n) => (total ? (100 * n) / total : 0);
  const queued = Math.max(0, total - done - t.shardsRunning);
  const canStop = live && S.config.actions && S.runs.active.some((r) => r.runId === m.id);
  const etaValue = !live ? fmtClock(elapsed)
    : fc ? `${fc.guessed || fc.scale !== 1 ? "~" : ""}${fmtDur(fc.left)}` : "–";
  const etaHint = !live ? m.finished ? "&nbsp;" : "until its last sign of life"
    : fc ? `<span title="${fc.scale !== 1 ? `the shards take ${fc.scale.toFixed(2)} times their estimates so far` : "by the estimates of earlier runs"}">done about ${esc(fmtHm(fc.end))}</span>` : "no estimates for this plan";
  return `<section class="card run-head">
      <div class="run-title">
        <h1>${esc(m.info.repoName)}</h1>
        <span class="mono muted" title="${esc(m.info.commit)}">${esc(m.info.commit.slice(0, 7))}</span>
        <span class="badge ${esc(st)}">${live ? `<span class="dot running"></span>` : ""}${esc(st)}</span>
        <span class="badge plain" title="where the shards ran">${esc(modeOf(m))}</span>
        <span class="actions">
          ${S.failures?.rerunCommand ? `<button class="btn small" type="button" data-copy="${esc(S.failures.rerunCommand)}" title="${esc(S.failures.rerunCommand)}">Copy rerun command</button>` : ""}
          ${canStop ? `<button class="btn small danger" type="button" data-stop="${esc(m.id)}">Stop run</button>` : ""}
        </span>
      </div>
      <div class="run-meta">
        <span title="repository">${esc(m.info.repo)}</span>
        <span>started ${esc(fmtTime(m.start))}</span>
        ${m.coordinator ? `<span>coordinator on <b>${esc(m.coordinator)}</b></span>` : ""}
        ${m.cancelReason ? `<span class="flag">cancelled: ${esc(m.cancelReason)}</span>` : ""}
        <span class="mono">${esc(m.id)}</span>
      </div>
      <div class="stats">
        <div class="stat wide"><div class="label">Shards</div>
          <div class="value">${done}<small> / ${total} done${t.shardsRunning ? ` · ${t.shardsRunning} running` : ""}${live && queued ? ` · ${queued} queued` : ""}</small></div>
          <div class="progress" role="img" aria-label="${done} of ${total} shards done">
            <i class="p" style="width:${w(t.shardsPassed)}%"></i><i class="k" style="width:${w(t.shardsFlaky)}%"></i><i class="f" style="width:${w(t.shardsFailed)}%"></i><i class="r" style="width:${w(t.shardsRunning)}%"></i></div>
        </div>
        <div class="stat"><div class="label">${live ? "Time left" : "Wall time"}</div><div class="value">${esc(etaValue)}</div><div class="hint">${etaHint}</div></div>
        <div class="stat"><div class="label">${live ? "Elapsed" : "Retries"}</div><div class="value">${live ? esc(fmtClock(elapsed)) : t.retries}</div><div class="hint">${live ? (t.retries ? plural(t.retries, "retry") : "&nbsp;") : t.retries ? "attempts run again" : "none needed"}</div></div>
        <div class="stat"><div class="label">Passed</div><div class="value pass">${t.passed}</div><div class="hint">${[t.flaky && `<span class="flag">${t.flaky} flaky</span>`, t.skipped && `${t.skipped} skipped`].filter(Boolean).join(" · ") || "&nbsp;"}</div></div>
        <div class="stat"><div class="label">Failed</div><div class="value ${t.failed || t.shardsFailed ? "fail" : ""}">${t.failed}</div><div class="hint">${t.shardsFailed ? plural(t.shardsFailed, "shard") + " failed" : "&nbsp;"}</div></div>
      </div>
    </section>`;
}

function renderFailures(m, live) {
  const f = S.failures;
  if (!f || (!f.tests.length && !f.shards.length)) return "";
  const retrying = new Set(f.retrying || []);
  const n = f.tests.length + f.shards.length;
  const test = (x) => `<details class="failure">
      <summary>
        <span class="name">${esc(x.name)}</span>
        <span class="where">${retrying.has(x.shard) ? `<span class="badge flaky">retrying</span> ` : ""}${esc(x.shard)} · ${esc(x.host ?? "?")}${x.attempt > 1 ? ` · attempt ${x.attempt}` : ""}</span>
        <span class="msg">${esc((x.message || x.outcome || "").split("\n")[0])}</span>
      </summary>
      <div class="failure-body">
        <div class="row">${x.className ? `<span class="faint">${esc(x.className)}</span>` : ""}${x.durationSeconds ? `<span class="faint">· ${esc(fmtDur(x.durationSeconds))}</span>` : ""}</div>
        ${x.message ? `<pre>${esc(x.message)}</pre>` : ""}
        ${x.stackTrace ? `<pre>${esc(x.stackTrace)}</pre>` : ""}
        ${x.command ? `<div class="row">${copyBox(x.command)}</div>` : ""}
      </div>
    </details>`;
  const shard = (x) => `<details class="failure">
      <summary>
        <span class="name">${esc(x.shard)} ${esc({ timedOut: "timed out", failed: "failed" }[x.outcome] ?? x.outcome)}</span>
        <span class="where">${retrying.has(x.shard) ? `<span class="badge flaky">retrying</span> ` : ""}${esc(x.host ?? "?")}${x.attempt > 1 ? ` · attempt ${x.attempt}` : ""}${x.exitCode != null ? ` · exit ${x.exitCode}` : ""}</span>
        <span class="msg">${esc(((x.error || x.trxError || "").trim().split("\n").pop()) || "no test named in its results")}</span>
      </summary>
      <div class="failure-body">${x.error ? `<pre>${esc(x.error)}</pre>` : ""}${x.trxError ? `<p class="faint">${esc(x.trxError)}</p>` : ""}</div>
    </details>`;
  return `<section class="card failures" aria-label="Failures">
      <div class="failures-head">
        <span>${esc(plural(n, f.tests.length ? "failure" : "failed shard"))}${live && retrying.size ? ` · ${retrying.size} being retried` : ""}</span>
        ${f.rerunCommand ? `<span class="cmd">${copyBox(f.rerunCommand, "Copy rerun")}</span>` : live ? `<span class="cmd faint" style="font-weight:400">rerun command once the run ends</span>` : ""}
      </div>
      ${f.tests.map(test).join("")}${f.shards.map(shard).join("")}
    </section>`;
}

// Live cluster traffic of the run's machines: the fleet view's rates (flock ui reads each machine's counters), polled
// while a fleet run is live and this page shows it.
let ratesAt = 0, ratesLoading = false;
async function pollRates() {
  if (ratesLoading || Date.now() - ratesAt < 5000) return;
  ratesLoading = true;
  ratesAt = Date.now();
  try {
    const f = await getJson("/api/fleet");
    S.rates = Object.fromEntries((f.machines || []).map((x) => [x.machine.name, x.rates || []]));
    scheduleRender();
  } catch { /* keep the last rates */ } finally {
    ratesLoading = false;
  }
}

/** Per machine: where its code, NuGet packages, browsers and Docker images came from, how long it waited, and its cluster traffic. */
function renderNetwork(m, live) {
  const hosts = [...m.hosts.values()].filter((h) => h.transfer || h.nuget || h.browsers || h.images || h.traffic);
  if (!hosts.length) return "";
  const rate = (h) => {
    const rates = freshRates(S.rates?.[h.name]);
    if (!live || !rates.length) return "";
    const series = rates.slice(-24).map((r) => r.sent + r.received);
    return `${rateHtml(rates)}${sparkline(series, { w: 110, h: 16, max: Math.max(1, ...series), cls: "net" })}`;
  };
  const sum = (f) => hosts.reduce((n, h) => n + (f(h) || 0), 0);
  const fromClient = sum((h) => h.transfer?.sources ? h.transfer.sources.filter((x) => x.from === "client").reduce((a, x) => a + x.bytes, 0)
    : (h.transfer?.bytes ?? 0) - (h.transfer?.peerBytes ?? 0));
  const fromPeers = sum((h) => h.transfer?.sources ? h.transfer.sources.filter((x) => x.from !== "client").reduce((a, x) => a + x.bytes, 0) : h.transfer?.peerBytes)
    + sum((h) => h.nuget?.peerBytes) + sum((h) => [...(h.browsers || []), ...(h.images || [])].reduce((a, x) => a + x.bytes, 0));
  const row = (h) => `<tr>
      <td class="machine">${esc(h.name)}</td>
      <td data-label="Code"><span>${h.transfer ? codeHtml(h.transfer) : `<span class="faint">–</span>`}</span></td>
      <td data-label="Ready"><span>${h.nuget?.contentSeconds != null ? `${esc(fmtDur(h.nuget.contentSeconds) || "0s")}<span class="faint"> · ${h.nuget.filesWritten ?? 0} files written</span>` : `<span class="faint">–</span>`}</span></td>
      <td data-label="NuGet"><span>${h.nuget ? nugetHtml(h.nuget) : `<span class="faint">–</span>`}</span></td>
      <td data-label="Browsers"><span>${h.browsers?.length ? browsersHtml(h.browsers) : `<span class="faint">–</span>`}</span></td>
      <td data-label="Images"><span>${h.images?.length ? browsersHtml(h.images) : `<span class="faint">–</span>`}</span></td>
      <td data-label="Traffic"><span>${h.traffic ? trafficHtml(h.traffic) : rate(h) || `<span class="faint">${live ? "…" : "–"}</span>`}</span></td>
    </tr>`;
  return `<div class="section-title">Network <span class="count">${esc(fmtBytes(fromClient))} from here · ${esc(fmtBytes(fromPeers))} between machines</span>
      <span class="right faint hide-narrow">⇄ from a peer · ↓ from here or the feeds</span></div>
    <section class="card table-wrap"><table class="net">
      <thead><tr><th>Machine</th><th>Code</th><th title="until its code was complete">Ready after</th><th>NuGet</th><th>Browsers</th><th title="Docker images copied from a peer; what no peer has, the tests pull">Images</th><th>${live ? "Traffic now" : "Cluster traffic"}</th></tr></thead>
      <tbody>${hosts.map(row).join("")}</tbody></table></section>`;
}

function renderFlaky(t) {
  if (!t.flakyTests.length) return "";
  return `<div class="section-title">Flaky <span class="count">failed, then passed on retry</span></div>
    <div class="card list">${t.flakyTests.map((f) => `<div class="li"><span><span class="badge flaky">flaky</span> ${esc(f.name)}</span><span class="faint">${esc(f.shard)}</span></div>`).join("")}</div>`;
}

function renderQueue(m, fc) {
  const queued = [...m.queue.values()];
  if (!queued.length) return "";
  const when = new Map((fc?.planned || []).map((p) => [key(p.shard, p.attempt), p]));
  // Retries first; of a long queue the rest is a number, for the timeline already shows where each goes.
  queued.sort((p, q) => (q.attempt > 1) - (p.attempt > 1));
  const shown = queued.slice(0, queued.length > 16 ? 12 : 16);
  return `<div class="section-title">Queued <span class="count">${queued.length}</span></div>
    <div class="queue">${shown.map((q) => {
      const p = when.get(key(q.shard, q.attempt));
      return `<span class="chip ${q.attempt > 1 ? "retry" : ""}" title="${esc(`${q.shard}${p ? `\nforecast: ${p.host}, about ${fmtHm(p.start)}` : ""}`)}">${esc(q.shard)}${q.attempt > 1 ? ` · attempt ${q.attempt}${q.retriedTests ? ` · ${plural(q.retriedTests.length, "test")}` : ""}` : ""}</span>`;
    }).join("")}${queued.length > shown.length ? `<span class="chip">and ${queued.length - shown.length} more</span>` : ""}</div>`;
}

function lastActivity(m) {
  let t = m.start;
  for (const a of m.attempts.values()) t = Math.max(t, a.end ?? a.start);
  for (const h of m.hosts.values()) for (const b of h.builds) t = Math.max(t, b.end ?? b.start);
  return t;
}

function hostAttempts(m, name) {
  return [...m.attempts.values()].filter((a) => a.host === name).sort((a, b) => a.start - b.start);
}

// Warm environment badge (docs/warm-env.md): only for runs whose plan has an environment.
function envBadge(m, h) {
  if (!m.info?.envKey && ![...m.hosts.values()].some((x) => x.env)) return "";
  const env = h.env ?? { state: "none" };
  const tip = {
    none: "no warm environment on this machine (yet)",
    starting: `starting environment ${env.key ?? ""}`,
    warm: `${env.reused ? `reused environment ${env.key}, AppHost up ${fmtDur(env.uptime)}` : `started environment ${env.key} in ${fmtDur(env.seconds)}`}${env.url ? `\ndashboard ${env.url}` : ""}`,
    failed: `environment failed; shards run without it\n${(env.error ?? "").split("\n").slice(0, 6).join("\n")}`,
  }[env.state];
  const label = `env ${env.state}`;
  const badge = env.state === "warm" && /^https?:\/\//.test(env.url ?? "")
    ? `<a class="env-badge warm" href="${esc(env.url)}" target="_blank" rel="noopener" title="${esc(tip)}">${esc(label)}</a>`
    : `<span class="env-badge ${esc(env.state)}" title="${esc(tip)}">${esc(label)}</span>`;
  return badge + purgedBadge(h.purged);
}

function purgedBadge(p) {
  if (!p) return "";
  const list = (word, xs) => (xs.length ? `\n${plural(xs.length, word)}: ${xs.join(", ")}` : "");
  const tip = `AppHost changed: replaced environment ${p.keys.join(", ") || "(directory already gone)"}` + list("container", p.containers) + list("volume", p.volumes);
  return `<span class="env-badge purged" title="${esc(tip)}">old env purged</span>`;
}

function hostDetail(h) {
  if (h.status === "joined" && h.fleet) {
    const mc = h.machine;
    return [
      plural(h.slots, "slot"),
      mc ? `CPU ${pct(mc.load)}` : null,
      mc ? `${(mc.free / 1024).toFixed(1)} GiB free` : null,
      h.transfer?.bytes === 0 ? "code up to date" : h.transfer ? `code ${h.transfer.bytes != null ? fmtBytes(h.transfer.bytes) : ""}${h.transfer.peerBytes ? ` (${fmtBytes(h.transfer.peerBytes)} from peers)` : ""}${h.transfer.seconds != null ? ` in ${h.transfer.seconds}s` : ""}` : null,
      h.live && !h.traffic && freshRates(S.rates?.[h.name]).length
        ? (() => { const r = S.rates[h.name].at(-1); return `↑ ${fmtRate(r.sent)} ↓ ${fmtRate(r.received)}`; })() : null,
      h.coordinator ? "coordinator" : null,
    ].filter(Boolean).join(" · ");
  }
  if (h.status === "joined") return [h.ssh || "this machine", plural(h.slots, "slot")].join(" · ");
  if (h.status === "pending") return "probing…";
  return `${h.status}${h.reason ? `: ${h.reason.split("\n")[0]}` : ""}`;
}

function blockLabel(a, now) {
  const end = a.end ?? now;
  const dur = fmtDur((end - a.start) / 1000);
  const scope = a.retriedTests ? ` · ${plural(a.retriedTests.length, "failed test")}` : "";
  if (a.state === "running") return `${dur}${a.expected ? ` of ~${fmtDur(a.expected)}` : ""} · attempt ${a.attempt}${scope}`;
  const counts = a.passed != null ? ` · ${a.passed}✓${a.failed ? ` ${a.failed}✗` : ""}` : "";
  const flaky = a.flaky?.length ? ` · ${a.flaky.length} flaky` : "";
  const what = { retried: "failed, retried", timedOut: "timed out", lost: "machine lost, queued again", flaky: "passed" }[blockState(a)] ?? a.state;
  return `${dur} · ${what}${scope}${counts}${flaky}`;
}

function retryDetail(a) {
  const list = (title, names) => names?.length
    ? `\n${title}:\n${names.slice(0, 8).map((n) => `  ${n}`).join("\n")}${names.length > 8 ? `\n  … ${names.length - 8} more` : ""}` : "";
  return list("retried only", a.retriedTests) + list("flaky (failed, then passed)", a.flaky);
}

function renderTimeline(m, span, now, live, fc) {
  const x = (ts) => `${Math.max(0, Math.min(100, (100 * (ts - m.start)) / 1000 / span))}%`;
  const w = (a, b) => `${Math.max(0.4, (100 * (b - a)) / 1000 / span)}%`;
  const ticks = tickValues(span);
  const tickHtml = ticks.map((s) => `<span class="tick" style="left:${(100 * s) / span}%">${esc(fmtClock(s))}</span>`).join("");
  const nowLine = live ? `<i class="now-line" style="left:${x(now)}"></i>` : "";
  const gridHtml = `<div class="grid">${ticks.map((s) => `<i style="left:${(100 * s) / span}%"></i>`).join("")}${nowLine}</div>`;
  const planned = fc?.planned || [];

  const lanes = [...m.hosts.values()].map((h) => {
    const spark = h.samples.length > 1
      ? `<div class="spark-row" title="CPU over the run">${sparkline(h.samples.map((s) => s.cpu), { w: 120, h: 18 })}</div>` : "";
    const head = `<div class="lane-head"><div class="name"><span class="dot ${h.status === "joined" ? "passed" : h.status === "pending" ? "" : "failed"}"></span><span class="n">${esc(h.name)}</span>${envBadge(m, h)}</div>
      <div class="detail" title="${esc(h.reason || "")}">${esc(hostDetail(h))}</div>${spark}</div>`;
    if (h.status === "skipped" || (h.status === "pending" && !h.builds.length)) {
      return `<div class="lane off">${head}<div class="lane-body">${gridHtml}<div class="lane-note">${esc(h.status === "skipped" ? `not used: ${(h.reason || "").split("\n")[0]}` : "waiting…")}</div></div></div>`;
    }
    const rows = Array.from({ length: Math.max(1, h.slots) }, () => []);
    for (const b of h.builds) {
      const end = b.end ?? now;
      const label = `${b.state === "running" ? "building" : b.state === "failed" ? "build failed" : "build"} · ${fmtDur((end - b.start) / 1000)}`;
      const html = (row) => `<div class="block build ${esc(b.state)}" style="left:${x(b.start)};width:${w(b.start, end)}" title="${esc(`build ${b.project}\n${label}`)}">
        ${row === 0 ? `<span class="t">${esc(projectName(b.project))}</span><span class="s">${esc(label)}</span>` : ""}</div>`;
      rows.forEach((r, i) => r.push(html(i)));
    }
    for (const a of hostAttempts(m, h.name)) {
      const end = a.end ?? now;
      const cls = blockState(a);
      const tag = clickable(a) ? "button" : "div";
      const label = blockLabel(a, now);
      const title = `${a.shard} (attempt ${a.attempt})\n${label}${retryDetail(a)}${clickable(a) ? "\nclick for failed tests" : ""}`;
      const row = rows[Math.min(a.slot, rows.length - 1)];
      let extra = "", over = "";
      if (a.state === "running" && a.expected) {
        const share = ((now - a.start) / 1000) / a.expected;
        over = share > 1 ? " over" : "";
        extra = `<span class="est" style="width:${Math.min(100, 100 * share)}%"></span>`;
      }
      row.push(`<${tag} class="block ${esc(cls)}${over}" style="left:${x(a.start)};width:${w(a.start, end)}" title="${esc(title)}"
        ${clickable(a) ? `type="button" data-shard="${esc(a.shard)}" data-attempt="${a.attempt}" aria-label="${esc(`${a.shard}, ${label}. Show failed tests`)}"` : ""}>
        ${extra}<span class="t">${esc(blockName(m, a.shard))}</span><span class="s">${esc(label)}</span></${tag}>`);
      if (live && fc && a.state === "running" && a.expectedEnd > now)
        row.push(`<div class="block queued tail" style="left:${x(now)};width:${w(now, a.expectedEnd)}" title="${esc(`${a.shard}: about ${fmtDur((a.expectedEnd - now) / 1000)} left`)}"></div>`);
    }
    for (const p of planned.filter((p) => p.host === h.name)) {
      const row = rows[Math.min(p.slot, rows.length - 1)];
      row.push(`<div class="block queued" style="left:${x(p.start)};width:${w(p.start, p.end)}" title="${esc(`${p.shard}: forecast, about ${fmtHm(p.start)} to ${fmtHm(p.end)}`)}">
        <span class="t">${esc(blockName(m, p.shard))}</span><span class="s">~${esc(fmtDur(p.est))}${p.attempt > 1 ? ` · attempt ${p.attempt}` : ""}</span></div>`);
    }
    const note = h.status === "dropped" ? `<div class="lane-note">${esc(h.reason?.split("\n")[0] || "dropped")}</div>` : "";
    return `<div class="lane ${h.status === "dropped" ? "off" : ""}">${head}<div class="lane-body">${gridHtml}${rows.map((r) => `<div class="row">${r.join("")}</div>`).join("")}${note}</div></div>`;
  }).join("");

  return `<div class="timeline" role="figure" aria-label="Shards per machine and slot over time">
      <div class="axis"><div></div><div class="track">${tickHtml}</div></div>
      ${lanes || `<div class="lane-note">No machine has joined yet.</div>`}
    </div>
    <div class="legend"><span><i class="build"></i>build</span><span><i class="running"></i>running (shade: share of its estimate)</span><span><i class="passed"></i>passed</span><span><i class="flaky"></i>passed, flaky tests</span><span><i class="failed"></i>failed / timed out</span><span><i class="retried"></i>failed, retried</span><span><i class="lost"></i>machine lost</span></div>`;
}

function renderList(m, span, now) {
  const bar = (start, end, cls) =>
    `<div class="bar"><i class="${esc(cls)}" style="left:${(100 * (start - m.start)) / 1000 / span}%;width:${Math.max(0.5, (100 * (end - start)) / 1000 / span)}%"></i></div>`;

  return `<div class="lane-list">${[...m.hosts.values()].map((h) => {
    const items = [];
    for (const b of h.builds) {
      const end = b.end ?? now;
      items.push({ start: b.start, html: `<div class="item">
        <span class="t"><span class="tag ${esc(b.state === "passed" ? "build" : b.state)}">build</span>${esc(projectName(b.project))}</span>
        <span class="d">${esc(fmtDur((end - b.start) / 1000))}</span>${bar(b.start, end, b.state === "passed" ? "build" : b.state)}</div>` });
    }
    for (const a of hostAttempts(m, h.name)) {
      const end = a.end ?? now;
      const cls = blockState(a);
      const tag = clickable(a) ? "button" : "div";
      const counts = a.passed != null ? `${a.passed} passed${a.failed ? ` · ${a.failed} failed` : ""}${a.skipped ? ` · ${a.skipped} skipped` : ""}${a.flaky?.length ? ` · ${a.flaky.length} flaky` : ""}` : "";
      items.push({ start: a.start, html: `<${tag} class="item" ${clickable(a) ? `type="button" data-shard="${esc(a.shard)}" data-attempt="${a.attempt}"` : ""}>
        <span class="t"><span class="tag ${esc(cls)}">${esc({ timedOut: "timed out", lost: "lost" }[cls] ?? cls)}</span>${esc(a.shard)}</span>
        <span class="d">${esc(fmtDur((end - a.start) / 1000))}${a.state === "running" && a.expected ? ` / ~${esc(fmtDur(a.expected))}` : ""}</span>
        <span class="s">slot ${a.slot + 1}${a.attempt > 1 ? ` · attempt ${a.attempt}` : ""}${a.retriedTests ? ` · retried ${esc(plural(a.retriedTests.length, "failed test"))}` : ""}${counts ? ` · ${esc(counts)}` : ""}${clickable(a) ? " · tap for details" : ""}</span>
        ${bar(a.start, end, cls)}</${tag}>` });
    }
    items.sort((p, q) => p.start - q.start);
    const body = items.length ? items.map((i) => i.html).join("")
      : `<div class="lane-note">${esc(h.status === "skipped" ? "not used in this run" : h.status === "dropped" ? (h.reason?.split("\n")[0] || "dropped") : "waiting…")}</div>`;
    return `<section class="card host-card"><div class="lane-head"><div class="name"><span class="dot ${h.status === "joined" ? "passed" : h.status === "pending" ? "" : "failed"}"></span>${esc(h.name)}${envBadge(m, h)}</div><div class="detail">${esc(hostDetail(h))}</div></div>${body}</section>`;
  }).join("")}</div>`;
}

/** "Contoso.Shop.Orders.Tests-shard-2" becomes "Orders.Tests-shard-2": the part that tells shards apart. */
function blockName(m, id) {
  const stem = projectName(m.shards.get(id)?.project);
  if (!stem || !id.startsWith(stem + "-")) return id;
  return `${stem.split(".").slice(-2).join(".")}${id.slice(stem.length)}`;
}

// ------------------------------------------------------------------ one shard's failed tests (drawer)

export async function openShard(shard, attempt) {
  const m = S.model;
  const a = m?.attempts.get(key(shard, attempt));
  $("drawer-title").innerHTML = `<h2>${esc(shard)}</h2><div class="sub">attempt ${attempt}${a ? ` on ${esc(a.host)} · ${esc(blockLabel(a, Date.now()))}` : ""}</div>`;
  $("drawer-body").innerHTML = `<div class="placeholder">Loading failed tests…</div>`;
  openDrawer();

  let data;
  try {
    data = await getJson(`/api/runs/${encodeURIComponent(m.id)}/shards/${encodeURIComponent(shard)}/failures?attempt=${attempt}`);
  } catch (err) {
    $("drawer-body").innerHTML = `<div class="placeholder">Could not load failures: ${esc(err.message)}</div>`;
    return;
  }
  const tests = data.tests || [];
  let html = tests.length
    ? tests.map((t) => `<article>
        <h3>${esc(t.name)}</h3>
        ${t.className ? `<div class="faint">${esc(t.className)} · ${esc(t.outcome)}${t.durationSeconds ? ` · ${esc(fmtDur(t.durationSeconds))}` : ""}</div>` : ""}
        ${t.message ? `<pre>${esc(t.message)}</pre>` : ""}
        ${t.stackTrace ? `<details open><summary>Stack trace</summary><pre>${esc(t.stackTrace)}</pre></details>` : ""}
      </article>`).join("")
    : `<p class="muted">No failed tests in the TRX${data.trxError ? ` (${esc(data.trxError)})` : ""}. Exit code ${esc(data.exitCode ?? "?")}.</p>`;
  if (data.error && (!tests.length || data.outcome === "timedOut"))
    html += `<details ${tests.length ? "" : "open"}><summary>Output tail</summary><pre>${esc(data.error)}</pre></details>`;
  if (data.trx) html += `<p class="faint mono" style="font-size:12px;margin-top:14px">${esc(data.trx)}</p>`;
  $("drawer-body").innerHTML = html;
}

let opener = null;

export function openDrawer() {
  if ($("drawer").hidden) opener = document.activeElement;
  $("drawer").hidden = false;
  $("scrim").hidden = false;
  $("drawer-close").focus();
}

export function closeDrawer() {
  if (!$("drawer").hidden && opener?.isConnected) opener.focus();
  opener = null;
  $("drawer").hidden = true;
  $("scrim").hidden = !document.body.classList.contains("show-runs");
}

export async function stopRun(id) {
  if (!confirm(`Stop run ${id}? flock cancels its shards and cleans up, as with Ctrl-C.`)) return;
  try {
    await postJson(`/api/runs/${encodeURIComponent(id)}/stop`);
    toast("Stopping the run…");
  } catch (err) {
    toast(`Could not stop it: ${err.message}`, { error: true });
  }
}
