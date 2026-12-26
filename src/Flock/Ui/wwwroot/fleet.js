// The fleet page: one card per machine from /api/fleet (polled every 3 s while open), drain buttons, and the fleet
// doctor's findings inline.

import { S } from "./state.js";
import { $, esc, plural, fmtDur, fmtAgo, fmtBytes, fmtTime, getJson, postJson, copyBox, toast, sparkline, pct } from "./util.js";
import { codeHtml, nugetHtml, browsersHtml, trafficHtml, rateHtml, wakeHtml, freshRates } from "./net.js";

let loading = false;

export async function loadFleet() {
  // One request at a time: a fleet that is slow to answer must not pile up polls (and block the run's stream).
  if (S.route !== "fleet" || loading) return;
  loading = true;
  try {
    S.fleet = await getJson("/api/fleet");
  } catch (err) {
    S.fleet = { problem: `flock ui is not answering (${err.message})`, machines: [], runs: [] };
  } finally {
    loading = false;
  }
  if (S.route === "fleet") renderFleet();
}

export function renderFleetShell(page) {
  page.innerHTML = `<div class="narrow-page" id="fleet"></div>`;
  lastHtml.value = "";
  renderFleet();
}

const lastHtml = { value: "" };

export function renderFleet() {
  const root = $("fleet");
  if (!root) return;
  document.title = "Fleet · flock";
  const f = S.fleet;
  if (!f) {
    root.innerHTML = `<div class="placeholder">Reading the fleet…</div>`;
    lastHtml.value = "";
    return;
  }
  const machines = f.machines || [];
  const online = machines.filter((x) => x.machine.state === "online").length;
  const draining = machines.filter((x) => x.machine.draining).length;
  const busy = machines.reduce((n, x) => n + (x.machine.state === "offline" ? 0 : x.machine.busySlots), 0);
  const slots = machines.reduce((n, x) => n + (x.machine.state === "offline" ? 0 : x.machine.slots), 0);
  const doctor = S.doctor;
  const html = f.none ? `
    <div class="page-head"><h1>Fleet</h1></div>
    <div class="placeholder">
      <p>This machine is in no fleet, so <span class="mono">flock test</span> uses it alone, or the SSH hosts you listed. Add a machine that you reach over SSH
        with a key, from inside a repository. The first one also keeps the fleet's state: take one that is always on and has Docker.</p>
      ${copyBox("flock fleet add-machine server --ssh me@server --store --repo .")}
      <p><a href="https://github.com/Sossenbinder/Flock/blob/main/docs/fleet.md" target="_blank" rel="noreferrer">How a fleet works, step by step</a></p>
    </div>` : `
    <div class="page-head">
      <h1>Fleet</h1>
      ${f.cluster ? `<span class="mono muted">${esc(f.cluster)} · store ${esc(f.store)}</span>` : ""}
      <div class="actions">
        ${machines.length ? `<span class="badge ${online === machines.length ? "online" : "stale"}">${online} of ${plural(machines.length, "machine")} online</span>` : ""}
        ${draining ? `<span class="badge draining">${draining} draining</span>` : ""}
        ${slots ? `<span class="badge plain">${busy} of ${plural(slots, "slot")} busy</span>` : ""}
        ${S.config.actions ? `<button class="btn" type="button" data-doctor ${doctor?.running ? "disabled" : ""}>${doctor?.running ? "Checking…" : "Run doctor"}</button>` : ""}
      </div>
    </div>
    ${f.problem ? `<div class="banner">${esc(f.problem)}</div>` : ""}
    ${renderDoctorSummary(doctor)}
    ${machines.length ? `<div class="machines">${machines.map((x) => machineCard(x, f, doctor)).join("")}</div>` : ""}
    <div class="section-title">Runs in the fleet <span class="count">${(f.runs || []).length || ""}</span></div>
    ${(f.runs || []).length ? `<div class="card list">${f.runs.map(fleetRun).join("")}</div>` : `<div class="placeholder">No run in progress</div>`}`;
  if (html === lastHtml.value) return;
  lastHtml.value = html;
  root.innerHTML = html;
}

/** A machine only machines.json knows (off since before the fleet's list started): its name, and a way to wake it. */
function registeredCard({ machine: m, wake }, f, doctor) {
  const machineDoctor = doctor?.machines?.find((x) => x.name === m.name);
  return `<article class="card machine offline" data-machine="${esc(m.name)}">
      <div class="head">
        <span class="dot offline"></span><h3>${esc(m.name)}</h3>
        <span class="badge offline">offline</span>
        ${wakeButton(m, wake)}
      </div>
      <p class="faint" style="margin:0;font-size:13px">In machines.json, not seen by the fleet since its machine list started: off, or its agent is not running.</p>
      <dl class="kv">${wake ? `<dt>Wake-on-LAN</dt><dd>${wakeHtml(wake, f.wakeOnRun)}</dd>` : `<dt>Wake-on-LAN</dt><dd class="faint">no MAC address recorded (flock fleet add-machine records it)</dd>`}</dl>
      ${machineDoctor ? renderChecks(machineDoctor) : ""}
    </article>`;
}

function wakeButton(m, wake) {
  return S.config.actions && wake && m.state === "offline"
    ? `<button class="btn small" type="button" data-wake="${esc(m.name)}" title="send a Wake-on-LAN packet to ${esc(wake.mac)}">Wake</button>` : "";
}

function machineCard(x, f, doctor) {
  if (x.machine.registered) return registeredCard(x, f, doctor);
  const { machine: m, shards, coordinates, samples, lastTransfer, lastNuget, lastBrowsers, lastImages, lastTraffic, rates, wake } = x;
  const used = m.memoryTotalMb ? 1 - m.memoryAvailableMb / m.memoryTotalMb : 0;
  const state = m.state === "online" && m.draining ? "draining" : m.state;
  const now = Date.now();
  const runName = (id) => {
    const r = (f.runs || []).find((x) => x.runId === id);
    return r ? `${r.repoName} ${id.slice(-6)}` : id;
  };
  const cpu = samples.map((s) => s.cpu);
  const mem = samples.map((s) => s.memory);
  const pips = Array.from({ length: m.slots }, (_, i) => `<i class="${i < m.busySlots ? "busy" : ""}"></i>`).join("");
  const running = shards.map((s) =>
    `<span class="chip run" title="${esc(s.runId)}">${esc(s.shard)}${s.attempt > 1 ? ` · attempt ${s.attempt}` : ""} · ${esc(fmtDur((now - Date.parse(s.since)) / 1000))}</span>`);
  const coord = coordinates.map((id) => `<span class="chip" title="${esc(id)}">coordinator · ${esc(runName(id))}</span>`);
  const tools = [
    ...m.tools.map((t) => `<span class="chip" title="present">${esc(t)}</span>`),
    ...m.missingTools.map((t) => `<span class="chip missing" title="missing: shards that need it go elsewhere">${esc(t)} missing</span>`),
  ];
  const build = m.otherBuild
    ? `<span class="flag" title="another flock build than this one (${esc(S.config.build)}); flock test updates it before its next fleet run, or: flock fleet update ${esc(m.name)}">out of date</span>`
    : `<span class="faint">current</span>`;
  const proto = m.protocol && m.protocol !== S.config.protocol ? ` <span class="flag bad">protocol ${m.protocol}, this flock speaks ${S.config.protocol}</span>` : m.protocol ? ` · protocol ${m.protocol}` : "";
  const traffic = (rates || []).map((r) => r.sent + r.received);
  const peak = Math.max(1, ...traffic);
  const live = m.state !== "offline" && freshRates(rates).length
    ? `<div class="meter-box net"><div class="label"><span>Cluster traffic</span><b>${rateHtml(rates)}</b></div>${sparkline(traffic, { w: 320, h: 26, max: peak, cls: "net" })}</div>` : "";
  const lastRun = (info) => (info ? ` <span class="faint" title="${esc(info.runId)}">· ${esc(fmtAgo(info.at))}</span>` : "");
  const network = [
    lastTransfer ? `<dt>Code</dt><dd>${codeHtml(lastTransfer)}${lastRun(lastTransfer)}</dd>` : "",
    lastNuget ? `<dt>NuGet</dt><dd>${nugetHtml(lastNuget)}${lastRun(lastNuget)}</dd>` : "",
    lastBrowsers ? `<dt>Browsers</dt><dd>${browsersHtml(lastBrowsers.sources)}${lastRun(lastBrowsers)}</dd>` : "",
    lastImages ? `<dt>Images</dt><dd>${browsersHtml(lastImages.sources)}${lastRun(lastImages)}</dd>` : "",
    lastTraffic ? `<dt>Run traffic</dt><dd>${trafficHtml(lastTraffic)}${lastRun(lastTraffic)}</dd>` : "",
    wake ? `<dt>Wake-on-LAN</dt><dd>${wakeHtml(wake, f.wakeOnRun)}</dd>` : "",
  ].join("");
  const machineDoctor = doctor?.machines?.find((x) => x.name === m.name);
  const drainBtn = S.config.actions && m.state !== "offline"
    ? `<button class="btn small ${m.draining ? "" : "danger"}" type="button" data-drain="${esc(m.name)}" data-on="${m.draining ? "false" : "true"}"
        title="${m.draining ? "take shards again" : "finish what it runs, then take no new shards (until undrained)"}">${m.draining ? "Undrain" : "Drain"}</button>` : "";
  return `<article class="card machine ${esc(m.state)}" data-machine="${esc(m.name)}">
      <div class="head">
        <span class="dot ${esc(state)}"></span><h3>${esc(m.name)}</h3>
        <span class="badge ${esc(state)}">${esc(state)}</span>
        ${m.transient ? `<span class="badge plain" title="comes and goes: run coordinators are placed elsewhere">transient</span>` : ""}
        ${drainBtn}${wakeButton(m, wake)}
      </div>
      <div class="slots" title="${m.busySlots} of ${plural(m.slots, "slot")} busy">${pips}<span class="faint" style="margin-left:6px;font-size:12px">${m.busySlots}/${m.slots} slots</span></div>
      <div class="meters">
        <div class="meter-box"><div class="label"><span>CPU · ${m.cpus}</span><b>${pct(m.cpuLoad)}</b></div>${sparkline(cpu, { w: 150, h: 30 })}</div>
        <div class="meter-box"><div class="label"><span>Memory</span><b>${(m.memoryAvailableMb / 1024).toFixed(1)} GiB free</b></div>${sparkline(mem, { w: 150, h: 30, cls: "mem" })}</div>
        ${live}
      </div>
      <dl class="kv">
        <dt>flock</dt><dd><span class="mono">${esc(m.version)}${m.build ? ` · ${esc(m.build)}` : ""}</span> ${build}${proto}</dd>
        <dt>.NET</dt><dd>${esc(m.dotnet ?? "–")}${m.docker ? " · docker" : ` · <span class="flag">no docker</span>`}</dd>
        ${tools.length ? `<dt>Tools</dt><dd class="chips">${tools.join("")}</dd>` : ""}
        ${m.environments.length ? `<dt>Warm</dt><dd>${m.environments.map((e) => `<div>${esc(e)}</div>`).join("")}</dd>` : ""}
        <dt>Now</dt><dd class="chips">${[...coord, ...running].join("") || (m.busySlots ? `<span class="faint">${plural(m.busySlots, "shard")} of another machine's run</span>` : `<span class="faint">idle</span>`)}</dd>
        <dt>Seen</dt><dd class="faint">${esc(fmtAgo(m.at))}${m.gone ? " · no longer in the fleet's machine list (its agent stopped); shown from what this page saw" : ""}</dd>
      </dl>
      ${network ? `<div class="net-head">Network <span class="faint">last run from here</span></div><dl class="kv">${network}</dl>` : ""}
      ${machineDoctor ? renderChecks(machineDoctor) : ""}
    </article>`;
}

function renderChecks(md) {
  const bad = md.checks.filter((c) => !c.ok);
  const good = md.checks.filter((c) => c.ok);
  const check = (c) => `<div class="check ${c.ok ? "ok" : "fail"}">
      <span class="mark">${c.ok ? "✓" : "✗"}</span>
      <span class="what"><b>${esc(c.item)}</b>: ${esc(c.detail)}${c.root ? `<span class="root">root</span>` : ""}</span>
      ${!c.ok && c.fix ? copyBox(c.fix) : ""}
    </div>`;
  return `<div class="checks">
      <div class="faint" style="font-size:12px">doctor: ${bad.length ? `<span class="flag bad">${plural(bad.length, "problem")}</span>` : `<span style="color:var(--pass)">all good</span>`}</div>
      ${bad.map(check).join("")}
      ${md.rootOneLiner && bad.filter((c) => c.root).length > 1 ? `<div class="check fail"><span class="mark">#</span><span class="what">all root fixes at once</span>${copyBox(md.rootOneLiner)}</div>` : ""}
      ${good.length ? `<details><summary class="faint" style="font-size:12px;cursor:pointer">${good.length} ok</summary>${good.map(check).join("")}</details>` : ""}
    </div>`;
}

function renderDoctorSummary(d) {
  if (!d) return "";
  if (d.running) return `<div class="banner" style="background:var(--run-soft);color:var(--run);border-color:var(--border)">Running flock fleet doctor: SSH to every machine in machines.json…</div>`;
  if (d.error) return `<div class="banner error">Doctor: ${esc(d.error)}</div>`;
  const listed = new Set((S.fleet?.machines || []).map((x) => x.machine.name));
  const unlisted = (d.machines || []).filter((x) => !listed.has(x.name));
  return `<section class="card" style="padding:12px 16px;margin-bottom:16px">
      <div style="display:flex;flex-wrap:wrap;gap:8px 14px;align-items:center">
        <b>Doctor</b>
        <span class="${d.problems ? "flag bad" : ""}" style="${d.problems ? "" : "color:var(--pass)"}">${d.problems ? plural(d.problems, "problem") : "all good"}</span>
        <span class="faint">${esc(d.header)} · checked ${esc(fmtTime(d.at))}</span>
      </div>
      <div class="checks" style="margin-top:10px">
        <div class="check ${d.store.ok ? "ok" : "fail"}"><span class="mark">${d.store.ok ? "✓" : "✗"}</span><span class="what"><b>store</b>: ${esc(d.store.detail)}</span>${!d.store.ok && d.store.fix ? copyBox(d.store.fix) : ""}</div>
        ${d.repository ? `<div class="faint" style="font-size:12.5px">${esc(d.repository)}</div>` : ""}
        ${d.empty ? `<div class="faint" style="font-size:12.5px">${esc(d.empty)}</div>` : ""}
      </div>
      ${unlisted.map((x) => `<div style="margin-top:10px"><b>${esc(x.name)}</b> <span class="faint">(${esc(x.ssh)}, not reporting to the fleet)</span>${renderChecks(x)}</div>`).join("")}
    </section>`;
}

function fleetRun(r) {
  return `<div class="li">
      <span>${r.local ? `<a href="/runs/${encodeURIComponent(r.runId)}" data-run="${esc(r.runId)}">${esc(r.repoName)}</a>` : `<b>${esc(r.repoName)}</b>`} <span class="mono faint">${esc(r.runId)}</span></span>
      <span class="faint">since ${esc(fmtTime(r.startedAt))}</span>
      <span class="sub">${r.local ? "started here" : "started on another machine"}${r.coordinator ? ` · coordinator on <b>${esc(r.coordinator)}</b>` : ""}</span>
    </div>`;
}

export async function drain(name, on) {
  try {
    await postJson(`/api/fleet/machines/${encodeURIComponent(name)}/drain`, { drain: on });
    toast(on ? `${name} finishes what it runs and takes no new shards` : `${name} takes shards again`);
  } catch (err) {
    toast(`Could not ${on ? "drain" : "undrain"} ${name}: ${err.message}`, { error: true });
  }
  lastHtml.value = ""; // the button was disabled by the click: draw the card again even if nothing else changed
  renderFleet();
  loadFleet();
}

export async function wake(name) {
  try {
    await postJson(`/api/fleet/machines/${encodeURIComponent(name)}/wake`, {});
    toast(`Wake-on-LAN packet sent to ${name}; it joins once it is up`);
  } catch (err) {
    toast(`Could not wake ${name}: ${err.message}`, { error: true });
  }
  lastHtml.value = "";
  renderFleet();
}

export async function runDoctor() {
  S.doctor = { running: true };
  renderFleet();
  try {
    S.doctor = await postJson("/api/fleet/doctor", {});
  } catch (err) {
    S.doctor = { error: err.message };
  }
  renderFleet();
}
