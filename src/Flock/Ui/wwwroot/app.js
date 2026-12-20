// flock live run view. Plain JS, no build step: events from /api/runs/{id}/stream are folded into a model and the
// selected run is re-rendered from it (on every event batch and once a second while it runs).
"use strict";

const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const narrow = window.matchMedia("(max-width: 760px)");

const state = {
  runs: { active: [], recent: [] },
  selected: null,      // run id
  follow: true,        // on "/": jump to the newest active run
  view: "run",         // "run" or "fleet" (/fleet)
  fleet: null,         // the last /api/fleet answer
  model: null,
  source: null,
  renderQueued: false,
};

// ------------------------------------------------------------------ formatting

function fmtDur(sec) {
  if (sec == null || !isFinite(sec)) return "";
  sec = Math.max(0, sec);
  if (sec < 60) return `${Math.floor(sec)}s`;
  const m = Math.floor(sec / 60), s = Math.floor(sec % 60);
  if (m < 60) return `${m}m ${String(s).padStart(2, "0")}s`;
  return `${Math.floor(m / 60)}h ${String(m % 60).padStart(2, "0")}m`;
}

function fmtClock(sec) {
  sec = Math.max(0, Math.floor(sec));
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
  const mm = String(m).padStart(h ? 2 : 1, "0"), ss = String(s).padStart(2, "0");
  return h ? `${h}:${mm}:${ss}` : `${mm}:${ss}`;
}

function fmtTime(ts) {
  return new Date(ts).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
}

function fmtAgo(ts) {
  const d = (Date.now() - Date.parse(ts)) / 1000;
  if (d < 60) return "just now";
  if (d < 3600) return `${Math.floor(d / 60)}m ago`;
  if (d < 86400) return `${Math.floor(d / 3600)}h ago`;
  return new Date(ts).toLocaleDateString([], { month: "short", day: "numeric" });
}

const plural = (n, word) => `${n} ${word}${n === 1 ? "" : "s"}`;

// ------------------------------------------------------------------ model

function newModel(id) {
  return {
    id, info: null, start: null, end: null, finished: null,
    hosts: new Map(),     // name -> { name, ssh, slots, status, reason, builds: [] }
    shards: new Map(),    // id -> { id, project, estimatedSeconds }
    attempts: new Map(),  // "shard#n" -> { shard, attempt, host, slot, start, end, state, retried, ... }
    queue: new Map(),     // "shard#n" -> { shard, attempt, retriedTests }
    retryScope: new Map(), // "shard#n" -> fully qualified names a partial retry runs (shardRetried)
  };
}

const key = (shard, attempt) => `${shard}#${attempt}`;

function host(m, name) {
  let h = m.hosts.get(name);
  if (!h) m.hosts.set(name, h = { name, slots: 1, status: "pending", builds: [] });
  return h;
}

function apply(m, e) {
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
    // Fleet mode (docs/fleet.md): live machine resources, the git transfer, and where the run's coordinator lives.
    case "machineStatus":
      host(m, e.host).machine = {
        cpus: e.cpus, load: e.cpuLoad, free: e.memoryAvailableMb, total: e.memoryTotalMb, busy: e.busySlots, version: e.version, online: e.online,
      };
      break;
    case "codeTransferred":
      host(m, e.host).transfer = { bytes: e.bytes, seconds: e.durationSeconds };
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
    // A machine installed required tools without root, or says which it could not (docs/fleet.md, round 8).
    case "toolsInstalled": {
      const h = host(m, e.host);
      h.reason = `${h.reason ? `${h.reason}; ` : ""}${e.reason}`;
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

function totals(m) {
  const t = { passed: 0, failed: 0, skipped: 0, flaky: 0, shardsPassed: 0, shardsFailed: 0, shardsRunning: 0 };
  for (const a of finalAttempts(m).values()) {
    if (a.state === "running") { t.shardsRunning++; continue; }
    t.passed += a.passed || 0;
    t.failed += a.failed || 0;
    t.skipped += a.skipped || 0;
    t.flaky += a.flaky?.length || 0;
    if (a.retried) continue; // its retry is queued; not decided yet
    if (a.state === "passed") t.shardsPassed++; else t.shardsFailed++;
  }
  return t;
}

const blockState = (a) => (a.state === "hostLost" ? "lost" : a.retried ? "retried" : a.state);
const clickable = (a) => a.end != null && ["failed", "timedOut", "retried"].includes(blockState(a));

function runState(m) {
  if (m.finished) return m.finished.outcome || "failed";
  const listed = [...state.runs.active, ...state.runs.recent].find((r) => r.runId === m.id);
  return listed?.state ?? "running";
}

// ------------------------------------------------------------------ run list

async function loadRuns() {
  try {
    const r = await fetch("/api/runs");
    if (!r.ok) return;
    state.runs = await r.json();
  } catch {
    return;
  }
  if (state.follow && state.view !== "fleet") {
    const want = state.runs.active[0]?.runId ?? (state.selected ? null : state.runs.recent[0]?.runId);
    if (want && want !== state.selected) select(want, { push: false, keepFollow: true });
  }
  renderRunList();
}

function renderRunList() {
  const item = (listed) => {
    const r = withLiveCounts(listed);
    const done = r.shardsPassed + r.shardsFailed;
    const sub = r.state === "running"
      ? `${done}/${r.shardsTotal} shards done${r.shardsRunning ? ` · ${r.shardsRunning} running` : ""}`
      : `${r.shardsPassed}/${r.shardsTotal} shards passed${r.shardsFailed ? ` · ${r.shardsFailed} failed` : ""}`;
    return `<button class="run-item" data-run="${esc(r.runId)}" aria-current="${r.runId === state.selected}">
      <span class="dot ${esc(r.state)}" title="${esc(r.state)}"></span>
      <span class="title">${esc(r.repoName)} <span class="mono faint">${esc((r.commit || "").slice(0, 7))}</span></span>
      <span class="when">${r.state === "running" ? "running" : esc(fmtAgo(r.startedAt))}</span>
      <span class="sub">${esc(sub)}</span>
    </button>`;
  };
  const { active, recent } = state.runs;
  $("run-list").innerHTML =
    `<h2>Active</h2>${active.length ? active.map(item).join("") : `<div class="empty">No run in progress</div>`}` +
    `<h2>Recent</h2>${recent.length ? recent.map(item).join("") : `<div class="empty">No finished runs yet</div>`}`;
}

/** The open run's list entry follows its event stream instead of the 3-second list poll. */
function withLiveCounts(r) {
  const m = state.model;
  if (!m?.info || r.runId !== m.id) return r;
  const t = totals(m);
  return { ...r, state: runState(m), shardsPassed: t.shardsPassed, shardsFailed: t.shardsFailed, shardsRunning: t.shardsRunning };
}

// ------------------------------------------------------------------ selection and streaming

function select(id, { push = true, keepFollow = false } = {}) {
  if (!keepFollow) state.follow = false;
  if (state.view === "fleet") {
    state.view = "run";
    if (id === state.selected && state.model) {
      if (push) history.pushState({ id }, "", `/runs/${encodeURIComponent(id)}`);
      render();
      return;
    }
  }
  if (push) history.pushState({ id }, "", `/runs/${encodeURIComponent(id)}`);
  if (document.body.classList.contains("show-runs")) showRuns(false);
  if (id === state.selected && state.model) return;
  state.selected = id;
  closeDrawer();
  state.source?.close();
  state.model = newModel(id);
  render();
  renderRunList();

  const src = new EventSource(`/api/runs/${encodeURIComponent(id)}/stream`);
  state.source = src;
  const model = state.model;
  src.onmessage = (msg) => {
    try { apply(model, JSON.parse(msg.data)); } catch { return; }
    scheduleRender();
  };
  src.addEventListener("end", () => {
    src.close();
    if (model.finished) loadRuns();
    scheduleRender();
  });
  src.onerror = () => {
    if (src.readyState === EventSource.CLOSED) scheduleRender();
  };
}

function scheduleRender() {
  if (state.renderQueued) return;
  state.renderQueued = true;
  requestAnimationFrame(() => { state.renderQueued = false; render(); });
}

// ------------------------------------------------------------------ run view

function render() {
  $("fleet-link").setAttribute("aria-current", String(state.view === "fleet"));
  if (state.view === "fleet") return renderFleet();
  const m = state.model;
  const root = $("run");
  if (!m) {
    root.innerHTML = `<div class="placeholder">No runs yet. Start one with <span class="mono">flock test --plan plan.json</span>.</div>`;
    $("topbar-title").textContent = "flock";
    return;
  }
  if (!m.info) {
    root.innerHTML = `<div class="placeholder">Loading run <span class="mono">${esc(m.id)}</span>…</div>`;
    return;
  }

  const now = Date.now();
  const st = runState(m);
  const live = st === "running";
  const end = m.end ?? (live ? now : lastActivity(m));
  const elapsed = (end - m.start) / 1000;
  const t = totals(m);
  const total = m.shards.size;
  $("topbar-title").textContent = `${m.info.repoName} · ${m.info.commit.slice(0, 7)}`;
  document.title = `${live ? "▶ " : ""}${m.info.repoName} ${m.info.commit.slice(0, 7)} · flock`;

  const pct = (n) => (total ? (100 * n) / total : 0);
  const header = `
    <header class="run-head">
      <div class="run-title">
        <h1>${esc(m.info.repoName)}</h1>
        <span class="mono muted" title="${esc(m.info.commit)}">${esc(m.info.commit.slice(0, 7))}</span>
        <span class="badge ${esc(st)}">${live ? `<span class="dot running"></span>` : ""}${esc(st)}</span>
      </div>
      <div class="run-meta">
        <span title="repository">${esc(m.info.repo)}</span>
        <span>started ${esc(fmtTime(m.start))}</span>
        <span class="mono">${esc(m.id)}</span>
      </div>
      <div class="stats">
        <div class="stat"><div class="label">Elapsed</div><div class="value">${esc(fmtClock(elapsed))}</div></div>
        <div class="stat"><div class="label">Shards</div>
          <div class="value">${t.shardsPassed + t.shardsFailed}<small> / ${total} done</small></div>
          <div class="progress" aria-hidden="true"><i class="p" style="width:${pct(t.shardsPassed)}%"></i><i class="f" style="width:${pct(t.shardsFailed)}%"></i><i class="r" style="width:${pct(t.shardsRunning)}%"></i></div>
        </div>
        <div class="stat"><div class="label">Passed</div><div class="value pass">${t.passed}${t.flaky ? `<small title="failed, then passed on retry"> · ${t.flaky} flaky</small>` : ""}</div></div>
        <div class="stat"><div class="label">Failed</div><div class="value ${t.failed ? "fail" : ""}">${t.failed}${t.skipped ? `<small> · ${t.skipped} skipped</small>` : ""}</div></div>
      </div>
    </header>`;

  const queued = [...m.queue.values()];
  const queue = queued.length
    ? `<div class="section-title">Queued <span>${queued.length}</span></div>
       <div class="queue">${queued.map((q) => `<span class="chip ${q.attempt > 1 ? "retry" : ""}" title="${esc(q.shard)}">${esc(q.shard)}${q.attempt > 1 ? ` · attempt ${q.attempt}${q.retriedTests ? ` · ${plural(q.retriedTests.length, "failed test")}` : ""}` : ""}</span>`).join("")}</div>`
    : "";

  const span = Math.max(elapsed, 10);
  const lanes = narrow.matches ? renderList(m, span, now) : renderTimeline(m, span, now);

  renderRunList();
  root.innerHTML = header + queue +
    `<div class="section-title">Hosts <span>${plural([...m.hosts.values()].filter((h) => h.status === "joined").length, "host")} in use</span></div>` +
    lanes;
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

// Warm environment badge (docs/warm-env.md): warm, starting, failed, or none. Only shown for runs whose plan has
// an environment.
function envBadge(m, h) {
  if (!m.info?.envKey && ![...m.hosts.values()].some((x) => x.env)) return "";
  const env = h.env ?? { state: "none" };
  const tip = {
    none: "no warm environment on this host (yet)",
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

// The AppHost changed (new envKey): flock removed the old environment's containers before starting the new one.
function purgedBadge(p) {
  if (!p) return "";
  const list = (word, xs) => (xs.length ? `\n${plural(xs.length, word)}: ${xs.join(", ")}` : "");
  const tip = `AppHost changed: replaced environment ${p.keys.join(", ") || "(directory already gone)"}`
    + list("container", p.containers) + list("volume", p.volumes);
  return `<span class="env-badge purged" title="${esc(tip)}">old env purged</span>`;
}

function fmtBytes(b) {
  return b < 1024 ? `${b} B` : b < 1024 * 1024 ? `${(b / 1024).toFixed(1)} KiB` : `${(b / 1024 / 1024).toFixed(1)} MiB`;
}

function hostDetail(h) {
  if (h.status === "joined" && h.fleet) {
    const mc = h.machine;
    return [
      "fleet agent",
      plural(h.slots, "slot"),
      mc ? `${mc.cpus} CPUs at ${Math.round(100 * (mc.load ?? 0))} %` : null,
      mc ? `${(mc.free / 1024).toFixed(1)} GB free` : null,
      h.transfer ? `fetched ${fmtBytes(h.transfer.bytes)}` : null,
      h.coordinator ? "runs the coordinator" : null,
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
  if (a.state === "running") return `${dur} · attempt ${a.attempt}${scope}`;
  const counts = a.passed != null ? ` · ${a.passed}✓${a.failed ? ` ${a.failed}✗` : ""}` : "";
  const flaky = a.flaky?.length ? ` · ${a.flaky.length} flaky` : "";
  const what = { retried: "failed, retried", timedOut: "timed out", lost: "host lost, queued again" }[blockState(a)] ?? a.state;
  return `${dur} · ${what}${scope}${counts}${flaky}`;
}

/** Tooltip lines naming a partial retry's tests and the flaky ones (first few of each). */
function retryDetail(a) {
  const list = (title, names) => names?.length
    ? `\n${title}:\n${names.slice(0, 8).map((n) => `  ${n}`).join("\n")}${names.length > 8 ? `\n  … ${names.length - 8} more` : ""}` : "";
  return list("retried only", a.retriedTests) + list("flaky (failed, then passed)", a.flaky);
}

function renderTimeline(m, span, now) {
  const x = (ts) => `${Math.max(0, Math.min(100, (100 * (ts - m.start)) / 1000 / span))}%`;
  const w = (a, b) => `${Math.max(0.4, (100 * (b - a)) / 1000 / span)}%`;
  const ticks = tickValues(span);
  const tickHtml = ticks.map((s) => `<span class="tick" style="left:${(100 * s) / span}%">${esc(fmtClock(s))}</span>`).join("");
  const gridHtml = `<div class="grid">${ticks.map((s) => `<i style="left:${(100 * s) / span}%"></i>`).join("")}</div>`;

  const lanes = [...m.hosts.values()].map((h) => {
    const head = `<div class="lane-head"><div class="name"><span class="dot ${h.status === "joined" ? "passed" : h.status === "pending" ? "" : "failed"}"></span>${esc(h.name)}${envBadge(m, h)}</div>
      <div class="detail" title="${esc(h.reason || "")}">${esc(hostDetail(h))}</div></div>`;
    if (h.status === "skipped" || (h.status === "pending" && !h.builds.length)) {
      return `<div class="lane off">${head}<div class="lane-body">${gridHtml}<div class="lane-note">${esc(h.status === "skipped" ? "not used in this run" : "waiting…")}</div></div></div>`;
    }
    const rows = Array.from({ length: Math.max(1, h.slots) }, () => []);
    // Builds occupy the whole host: draw them in every slot row.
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
      row.push(`<${tag} class="block ${esc(cls)}${a.flaky?.length ? " flaky" : ""}" style="left:${x(a.start)};width:${w(a.start, end)}" title="${esc(title)}"
        ${clickable(a) ? `data-shard="${esc(a.shard)}" data-attempt="${a.attempt}" aria-label="${esc(`${a.shard}, ${label}. Show failed tests`)}"` : ""}>
        <span class="t">${esc(blockName(m, a.shard))}</span><span class="s">${esc(label)}</span></${tag}>`);
    }
    const note = h.status === "dropped" ? `<div class="lane-note">${esc(h.reason?.split("\n")[0] || "dropped")}</div>` : "";
    return `<div class="lane ${h.status === "dropped" ? "off" : ""}">${head}<div class="lane-body">${gridHtml}${rows.map((r) => `<div class="row">${r.join("")}</div>`).join("")}${note}</div></div>`;
  }).join("");

  return `<div class="timeline" role="figure" aria-label="Shards per host over time">
      <div class="axis"><div></div><div class="track">${tickHtml}</div></div>
      ${lanes}
    </div>
    <div class="legend"><span><i class="build"></i>build</span><span><i class="running"></i>running</span><span><i class="passed"></i>passed</span><span><i class="passed flaky"></i>passed, with flaky tests</span><span><i class="failed"></i>failed / timed out</span><span><i class="retried"></i>failed, retried</span><span><i class="lost"></i>host lost</span></div>`;
}

function renderList(m, span, now) {
  const bar = (start, end, cls) =>
    `<div class="bar"><i class="${esc(cls)}" style="left:${(100 * (start - m.start)) / 1000 / span}%;width:${Math.max(0.5, (100 * (end - start)) / 1000 / span)}%"></i></div>`;

  return `<div class="lane-list">${[...m.hosts.values()].map((h) => {
    const items = [];
    for (const b of h.builds) {
      const end = b.end ?? now;
      items.push({ start: b.start, html: `<div class="item">
        <span class="t"><span class="tag ${esc(b.state === "passed" ? "" : b.state)}">build</span>${esc(projectName(b.project))}</span>
        <span class="d">${esc(fmtDur((end - b.start) / 1000))}</span>${bar(b.start, end, b.state === "passed" ? "build" : b.state)}</div>` });
    }
    for (const a of hostAttempts(m, h.name)) {
      const end = a.end ?? now;
      const cls = blockState(a);
      const tag = clickable(a) ? "button" : "div";
      const counts = a.passed != null ? `${a.passed} passed${a.failed ? ` · ${a.failed} failed` : ""}${a.skipped ? ` · ${a.skipped} skipped` : ""}${a.flaky?.length ? ` · ${a.flaky.length} flaky` : ""}` : "";
      items.push({ start: a.start, html: `<${tag} class="item" ${clickable(a) ? `data-shard="${esc(a.shard)}" data-attempt="${a.attempt}"` : ""}>
        <span class="t"><span class="tag ${esc(cls)}">${esc({ timedOut: "timed out", lost: "host lost" }[cls] ?? cls)}</span>${esc(a.shard)}</span>
        <span class="d">${esc(fmtDur((end - a.start) / 1000))}</span>
        <span class="s" title="${esc(retryDetail(a).trim())}">slot ${a.slot + 1}${a.attempt > 1 ? ` · attempt ${a.attempt}` : ""}${a.retriedTests ? ` · retried ${esc(plural(a.retriedTests.length, "failed test"))}` : ""}${counts ? ` · ${esc(counts)}` : ""}${clickable(a) ? " · tap for failed tests" : ""}</span>
        ${bar(a.start, end, cls)}</${tag}>` });
    }
    items.sort((p, q) => p.start - q.start);
    const body = items.length ? items.map((i) => i.html).join("")
      : `<div class="lane-note">${esc(h.status === "skipped" ? "not used in this run" : h.status === "dropped" ? (h.reason?.split("\n")[0] || "dropped") : "waiting…")}</div>`;
    return `<section class="host-card"><div class="lane-head"><span class="name">${esc(h.name)}</span>${envBadge(m, h)}<span class="detail">${esc(hostDetail(h))}</span></div>${body}</section>`;
  }).join("")}</div>`;
}

/**
 * Timeline label for a shard: "Leagues.Module.Profiles.Tests-shard-2" becomes "Profiles.Tests-shard-2" so the part
 * that tells shards apart survives a narrow block. The full id stays in the tooltip.
 */
function blockName(m, id) {
  const stem = projectName(m.shards.get(id)?.project);
  if (!stem || !id.startsWith(stem + "-")) return id;
  return `${stem.split(".").slice(-2).join(".")}${id.slice(stem.length)}`;
}

function projectName(path) {
  return (path || "").split("/").pop().replace(/\.csproj$/, "");
}

function tickValues(span) {
  const steps = [5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200];
  const step = steps.find((s) => span / s <= 8) ?? 7200;
  const out = [];
  for (let s = 0; s <= span; s += step) out.push(s);
  return out;
}

// ------------------------------------------------------------------ failures drawer

async function openFailures(shard, attempt) {
  const m = state.model;
  const a = m?.attempts.get(key(shard, attempt));
  $("drawer-title").innerHTML = `<h2>${esc(shard)}</h2><div class="sub">attempt ${attempt}${a ? ` on ${esc(a.host)} · ${esc(blockLabel(a, Date.now()))}` : ""}</div>`;
  $("drawer-body").innerHTML = `<div class="placeholder">Loading failed tests…</div>`;
  $("drawer").hidden = false;
  $("scrim").hidden = false;
  $("drawer-close").focus();

  let data;
  try {
    const r = await fetch(`/api/runs/${encodeURIComponent(m.id)}/shards/${encodeURIComponent(shard)}/failures?attempt=${attempt}`);
    data = await r.json();
    if (!r.ok) throw new Error(data.error || r.statusText);
  } catch (err) {
    $("drawer-body").innerHTML = `<div class="placeholder">Could not load failures: ${esc(err.message)}</div>`;
    return;
  }

  const tests = data.tests || [];
  let html = tests.length
    ? tests.map((t) => `<article class="failure">
        <h3>${esc(t.name)}</h3>
        ${t.className ? `<div class="cls">${esc(t.className)} · ${esc(t.outcome)}${t.durationSeconds ? ` · ${esc(fmtDur(t.durationSeconds))}` : ""}</div>` : ""}
        ${t.message ? `<pre>${esc(t.message)}</pre>` : ""}
        ${t.stackTrace ? `<details open><summary>Stack trace</summary><pre>${esc(t.stackTrace)}</pre></details>` : ""}
      </article>`).join("")
    : `<p class="muted">No failed tests in the TRX${data.trxError ? ` (${esc(data.trxError)})` : ""}. Exit code ${esc(data.exitCode ?? "?")}.</p>`;
  if (data.error && (!tests.length || data.outcome === "timedOut"))
    html += `<details ${tests.length ? "" : "open"}><summary>Output tail</summary><pre>${esc(data.error)}</pre></details>`;
  if (data.trx) html += `<p class="faint mono" style="font-size:12px;margin-top:14px">${esc(data.trx)}</p>`;
  $("drawer-body").innerHTML = html;
}

function closeDrawer() {
  $("drawer").hidden = true;
  $("scrim").hidden = true;
}

// ------------------------------------------------------------------ wiring

document.addEventListener("click", (ev) => {
  const fleetLink = ev.target.closest("[data-fleet]");
  if (fleetLink && !ev.ctrlKey && !ev.metaKey) {
    ev.preventDefault();
    history.pushState({ fleet: true }, "", "/fleet");
    if (document.body.classList.contains("show-runs")) showRuns(false);
    return showFleet();
  }
  const runBtn = ev.target.closest("[data-run]");
  if (runBtn) return select(runBtn.dataset.run);
  const shardBtn = ev.target.closest("[data-shard]");
  if (shardBtn) return openFailures(shardBtn.dataset.shard, Number(shardBtn.dataset.attempt));
});
$("drawer-close").addEventListener("click", closeDrawer);
$("scrim").addEventListener("click", () => { closeDrawer(); showRuns(false); });
$("open-runs").addEventListener("click", () => showRuns(true));
$("close-runs").addEventListener("click", () => showRuns(false));

function showRuns(on) {
  document.body.classList.toggle("show-runs", on);
  $("scrim").hidden = !on && $("drawer").hidden;
}
document.addEventListener("keydown", (ev) => { if (ev.key === "Escape") closeDrawer(); });
narrow.addEventListener("change", render);
window.addEventListener("popstate", () => routeFromUrl());

function routeFromUrl() {
  if (location.pathname === "/fleet") return showFleet();
  const match = location.pathname.match(/^\/runs\/([^/]+)$/);
  if (match) {
    state.follow = false;
    select(decodeURIComponent(match[1]), { push: false });
  } else {
    // "/" (also Back from /fleet): the run view, following the newest active run.
    state.view = "run";
    state.follow = true;
    render();
    loadRuns();
  }
}

// ------------------------------------------------------------------ fleet view (/fleet)

function showFleet() {
  closeDrawer();
  state.view = "fleet";
  state.follow = false;
  render();
  loadFleet();
}

async function loadFleet() {
  if (state.view !== "fleet") return;
  try {
    const r = await fetch("/api/fleet");
    if (r.ok) state.fleet = await r.json();
  } catch {
    state.fleet = { problem: "flock ui is not answering" , machines: [], runs: [] };
  }
  if (state.view === "fleet") renderFleet();
}

function renderFleet() {
  const f = state.fleet;
  $("topbar-title").textContent = "Fleet";
  document.title = "Fleet · flock";
  const root = $("run");
  if (!f) {
    root.innerHTML = `<div class="placeholder">Reading the fleet…</div>`;
    return;
  }
  const now = Date.now();
  const pct = (x) => `${Math.round(100 * (x ?? 0))} %`;
  const gb = (mb) => `${(mb / 1024).toFixed(1)} GB`;
  const runName = (id) => {
    const r = f.runs.find((x) => x.runId === id);
    return r ? `${r.repoName} ${id.slice(-6)}` : id;
  };
  const machine = ({ machine: m, shards, coordinates }) => {
    const used = m.memoryTotalMb ? 1 - m.memoryAvailableMb / m.memoryTotalMb : 0;
    const tools = [...m.tools.map((t) => esc(t)), ...m.missingTools.map((t) => `<span class="missing" title="missing">!${esc(t)}</span>`)];
    const running = shards.map((s) =>
      `<span class="chip" title="${esc(s.runId)}">${esc(s.shard)}${s.attempt > 1 ? ` · attempt ${s.attempt}` : ""} · ${esc(fmtDur((now - Date.parse(s.since)) / 1000))}</span>`);
    const coord = coordinates.map((id) => `<span class="chip coord" title="${esc(id)}">coordinator · ${esc(runName(id))}</span>`);
    return `<tr data-machine="${esc(m.name)}">
      <td><span class="dot ${m.state === "online" ? "passed" : m.state === "stale" ? "running" : "failed"}"></span> <b>${esc(m.name)}</b></td>
      <td>${esc(m.state)}${m.transient ? ` <span class="faint" title="comes and goes: run coordinators go elsewhere">transient</span>` : ""}</td>
      <td class="num">${m.busySlots}/${m.slots}</td>
      <td class="num">${m.cpus} at ${pct(m.cpuLoad)}<div class="meter"><i style="width:${pct(m.cpuLoad).replace(" ", "")}"></i></div></td>
      <td class="num">${gb(m.memoryAvailableMb)} free of ${gb(m.memoryTotalMb)}<div class="meter"><i style="width:${Math.round(100 * used)}%"></i></div></td>
      <td>${esc(m.dotnet ?? "-")}${m.docker ? "" : ` <span class="missing">no docker</span>`}</td>
      <td class="mono faint nowrap">${esc(m.version)}${m.otherBuild ? ` <span class="missing" title="another flock build than this one; flock test updates it before its next fleet run (or: flock fleet update)">other build</span>` : ""}</td>
      <td>${tools.join(" ") || (m.environments.length ? "" : `<span class="faint">-</span>`)}${m.environments.length ? `<div class="faint">${m.environments.map(esc).join("<br>")}</div>` : ""}</td>
      <td>${[...coord, ...running].join(" ") || (m.busySlots ? `<span class="faint">${plural(m.busySlots, "shard")} of another machine's run</span>` : `<span class="faint">idle</span>`)}</td>
    </tr>`;
  };
  const run = (r) => `<li><button class="link" data-run="${esc(r.runId)}" ${r.local ? "" : "disabled title=\"started on another machine\""}>${esc(r.repoName)} <span class="mono faint">${esc(r.runId)}</span></button>
    since ${esc(new Date(r.startedAt).toLocaleTimeString())}${r.coordinator ? ` · coordinator on <b>${esc(r.coordinator)}</b>` : ""}</li>`;
  root.innerHTML = `
    <header class="run-head">
      <div class="run-title"><h1>Fleet</h1>${f.cluster ? `<span class="mono muted">${esc(f.cluster)} via ${esc(f.store)}</span>` : ""}</div>
      <div class="muted">${f.machines.length ? `${f.machines.filter((x) => x.machine.state === "online").length} of ${plural(f.machines.length, "machine")} online` : ""}</div>
    </header>
    ${f.problem ? `<div class="placeholder fleet-problem">${esc(f.problem)}</div>` : ""}
    ${f.machines.length ? `<div class="fleet-scroll"><table class="fleet-table">
      <thead><tr><th>Machine</th><th>State</th><th>Slots</th><th>CPUs</th><th>Memory</th><th>.NET</th><th>Version</th><th>Tools · environments</th><th>Now</th></tr></thead>
      <tbody>${f.machines.map(machine).join("")}</tbody></table></div>` : ""}
    <h2 class="section-title">Runs in the fleet</h2>
    ${f.runs.length ? `<ul class="fleet-runs">${f.runs.map(run).join("")}</ul>` : `<div class="empty">No run in progress</div>`}`;
}

routeFromUrl();
render();
loadRuns();
setInterval(loadFleet, 3000);
setInterval(loadRuns, 3000);
setInterval(() => { if (state.model && runState(state.model) === "running") scheduleRender(); }, 1000);
