// The history page: past runs from /api/history (wall time, outcome, machines), a wall-time trend, and the slowest
// classes and flakiest tests over those runs.

import { S } from "./state.js";
import { $, esc, plural, fmtDur, fmtDay, getJson } from "./util.js";

let loading = false;

export async function loadHistory() {
  if (S.route !== "history" || loading) return;
  loading = true;
  try {
    const q = S.historyRepo ? `?repo=${encodeURIComponent(S.historyRepo)}` : "";
    S.history = await getJson(`/api/history${q}`);
  } catch (err) {
    S.history = { error: err.message, runs: [], slowestClasses: [], flakiestTests: [], repos: [] };
  } finally {
    loading = false;
  }
  if (S.route === "history") renderHistory();
}

export function renderHistoryShell(page) {
  page.innerHTML = `<div class="narrow-page" id="history"></div>`;
  lastHtml = "";
  renderHistory();
}

let lastHtml = "";

export function renderHistory() {
  const root = $("history");
  if (!root) return;
  document.title = "History · flock";
  const h = S.history;
  if (!h) {
    root.innerHTML = `<div class="placeholder">Reading the runs…</div>`;
    lastHtml = "";
    return;
  }
  const runs = h.runs || [];
  const done = runs.filter((r) => r.state !== "running" && r.durationSeconds != null);
  const passed = done.filter((r) => r.state === "passed").length;
  const walls = done.filter((r) => r.state === "passed" || r.state === "failed").map((r) => r.durationSeconds).sort((a, b) => a - b);
  const median = walls.length ? walls[Math.floor(walls.length / 2)] : null;
  const flakyRuns = done.filter((r) => r.flakyTests.length).length;
  const repoOptions = (h.repos || []).map((r) => `<option value="${esc(r.repo)}" ${r.repo === S.historyRepo ? "selected" : ""}>${esc(r.repoName)} · ${esc(r.repo)}</option>`).join("");

  const html = `
    <div class="page-head">
      <h1>History</h1>
      <div class="actions">
        <select id="history-repo" aria-label="Repository"><option value="">All repositories</option>${repoOptions}</select>
      </div>
    </div>
    ${h.error ? `<div class="banner error">${esc(h.error)}</div>` : ""}
    ${h.error ? "" : !runs.length ? `<div class="placeholder">No runs yet. Each run started on this machine is kept here.</div>` : `
    <div class="summary-row">
      <div class="stat"><div class="label">Runs</div><div class="value">${runs.length}</div><div class="hint">${esc(runs.length ? `since ${fmtDay(runs[runs.length - 1].startedAt)}` : "")}</div></div>
      <div class="stat"><div class="label">Passed</div><div class="value ${passed === done.length ? "pass" : ""}">${done.length ? Math.round((100 * passed) / done.length) : 0}%</div><div class="hint">${passed} of ${done.length} finished</div></div>
      <div class="stat"><div class="label">Median wall time</div><div class="value">${esc(median != null ? fmtDur(median) : "–")}</div><div class="hint">passed and failed runs</div></div>
      <div class="stat"><div class="label">Runs with flaky tests</div><div class="value">${flakyRuns}</div><div class="hint">${esc(plural(h.flakiestTests.length, "test"))} flaky at least once</div></div>
    </div>
    <section class="card chart-card">
      <h2>Wall time per run <span class="faint" style="font-weight:400">(oldest left; click a bar to open the run)</span></h2>
      ${trendChart(runs.slice(0, 60).reverse(), median)}
    </section>
    <div class="two-col">
      <section class="card"><h2>Slowest classes <span class="faint" style="font-weight:400">newest run that ran them · change from the run before</span></h2>${slowest(h.slowestClasses)}</section>
      <section class="card"><h2>Flakiest tests <span class="faint" style="font-weight:400">runs in which they failed, then passed</span></h2>${flakiest(h.flakiestTests, runs.length)}</section>
    </div>
    <div class="section-title">Runs <span class="count">${runs.length}</span></div>
    <section class="card table-wrap">${table(runs)}</section>`}`;
  if (html === lastHtml) return;
  lastHtml = html;
  root.innerHTML = html;
}

function trendChart(runs, median) {
  if (!runs.length) return "";
  // Drawn at the card's pixel width, so text and bars keep their size on any screen.
  const W = Math.max(300, ($("history")?.clientWidth ?? 1000) - 34), H = 190, padL = 46, padB = 22, padT = 8;
  const max = Math.max(...runs.map((r) => r.durationSeconds ?? 0), 1);
  const step = [5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200].find((s) => max / s <= 4) ?? 3600;
  const top = Math.ceil(max / step) * step;
  const slot = (W - padL) / Math.max(runs.length, 12);
  const bw = Math.min(28, slot * 0.75);
  const y = (v) => padT + (H - padT - padB) * (1 - v / top);
  const grid = [];
  for (let v = 0; v <= top; v += step)
    grid.push(`<line class="gridline" x1="${padL}" x2="${W}" y1="${y(v)}" y2="${y(v)}"/><text x="${padL - 6}" y="${y(v) + 4}" text-anchor="end">${esc(fmtDur(v) || "0s")}</text>`);
  const bars = runs.map((r, i) => {
    const v = r.durationSeconds ?? 0;
    const x = padL + i * slot + (slot - bw) / 2;
    const title = `${r.repoName} ${(r.commit || "").slice(0, 7)} · ${r.state} · ${fmtDur(v)}\n${fmtDay(r.startedAt)} · ${r.mode} · ${plural(r.machines.length, "machine")}${r.flakyTests.length ? ` · ${r.flakyTests.length} flaky` : ""}`;
    return `<rect class="bar ${esc(r.state)}" data-run="${esc(r.runId)}" x="${x.toFixed(1)}" y="${y(v).toFixed(1)}" width="${bw.toFixed(1)}" height="${Math.max(1, y(0) - y(v)).toFixed(1)}" rx="3"><title>${esc(title)}</title></rect>`;
  }).join("");
  const med = median != null ? `<line class="median" x1="${padL}" x2="${W}" y1="${y(median)}" y2="${y(median)}"><title>median ${esc(fmtDur(median))}</title></line>` : "";
  const first = runs[0], last = runs[runs.length - 1];
  // First and last date under the bars; with few runs (bars close together) one label for the range.
  const labels = runs.length >= 8
    ? `<text x="${padL}" y="${H - 5}">${esc(fmtDay(first.startedAt))}</text><text x="${padL + runs.length * slot}" y="${H - 5}" text-anchor="end">${esc(fmtDay(last.startedAt))}</text>`
    : `<text x="${padL}" y="${H - 5}">${esc(runs.length > 1 ? `${fmtDay(first.startedAt)} – ${fmtDay(last.startedAt)}` : fmtDay(first.startedAt))}</text>`;
  return `<svg class="chart" width="${W}" height="${H}" viewBox="0 0 ${W} ${H}" role="img" aria-label="Wall time per run">${grid.join("")}${bars}${med}${labels}</svg>`;
}

function slowest(list) {
  if (!list?.length) return `<p class="faint" style="padding:0 16px 12px">No class timings yet: each run writes them to the repository's .flock/runs/&lt;run&gt;/class-timings.json.</p>`;
  const max = Math.max(...list.map((c) => c.lastSeconds), 1);
  return `<div class="list">${list.map((c) => {
    const delta = c.previousSeconds != null ? c.lastSeconds - c.previousSeconds : null;
    const deltaText = delta == null ? "" : Math.abs(delta) < 0.5 ? "±0s" : `${delta > 0 ? "+" : "−"}${fmtDur(Math.abs(delta))}`;
    const cls = c.className.split(".").pop();
    return `<div class="li">
        <span title="${esc(c.className)}"><b>${esc(cls)}</b> <span class="faint">${esc(c.project)}</span></span>
        <span class="num">${esc(fmtDur(c.lastSeconds) || "0s")} <span class="${delta > 0.5 ? "flag bad" : "faint"}" style="font-size:12px">${esc(deltaText)}</span></span>
        <span class="sub"><span class="hbar"><i style="width:${(100 * c.lastSeconds) / max}%"></i></span>mean ${esc(fmtDur(c.meanSeconds) || "0s")} over ${plural(c.runs, "run")}</span>
      </div>`;
  }).join("")}</div>`;
}

function flakiest(list, total) {
  if (!list?.length) return `<p class="faint" style="padding:0 16px 12px">No flaky tests in these runs.</p>`;
  const max = Math.max(...list.map((f) => f.runs), 1);
  return `<div class="list">${list.map((f) => `<div class="li">
      <span style="overflow-wrap:anywhere">${esc(f.name)}</span>
      <span class="num"><b>${f.runs}</b><span class="faint"> / ${total}</span></span>
      <span class="sub"><span class="hbar flaky"><i style="width:${(100 * f.runs) / max}%"></i></span>last <a href="/runs/${encodeURIComponent(f.lastRunId)}" data-run="${esc(f.lastRunId)}">${esc(fmtDay(f.lastSeen))}</a></span>
    </div>`).join("")}</div>`;
}

function table(runs) {
  return `<table class="runs">
      <thead><tr><th>Started</th><th>Repository</th><th>State</th><th class="num">Wall time</th><th class="num hide-phone">Tests</th><th class="num hide-phone">Retries</th><th class="hide-phone">Mode</th><th class="hide-phone">Machines</th></tr></thead>
      <tbody>${runs.map((r) => `<tr data-run="${esc(r.runId)}">
        <td><a href="/runs/${encodeURIComponent(r.runId)}">${esc(fmtDay(r.startedAt))}</a></td>
        <td><b>${esc(r.repoName)}</b> <span class="mono faint hide-phone">${esc((r.commit || "").slice(0, 7))}</span></td>
        <td><span class="badge ${esc(r.state)}">${esc(r.state)}</span>${r.flakyTests.length ? ` <span class="badge flaky" title="${esc(r.flakyTests.join("\n"))}">${r.flakyTests.length} flaky</span>` : ""}</td>
        <td class="num">${esc(r.durationSeconds != null ? fmtDur(r.durationSeconds) : "–")}</td>
        <td class="num hide-phone">${r.passed}${r.failed ? ` <span class="flag bad">${r.failed}✗</span>` : ""}${r.skipped ? ` <span class="faint">${r.skipped} skipped</span>` : ""}</td>
        <td class="num hide-phone">${r.retries || ""}</td>
        <td class="hide-phone">${esc(r.mode)}</td>
        <td class="hide-phone" title="${esc(r.machines.join(", "))}">${esc(r.machines.length > 3 ? `${r.machines.slice(0, 3).join(", ")} +${r.machines.length - 3}` : r.machines.join(", "))}</td>
      </tr>`).join("")}</tbody></table>`;
}
