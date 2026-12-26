// flock ui. Plain ES modules served by flock itself, no build step: run.js (live runs), fleet.js, history.js.
// Routes: / (follows the newest active run), /runs/{id}, /fleet, /history.

import { S, hooks } from "./state.js";
import { $, esc, narrow, getJson, postJson, copyText, toast, copyBox, shellQuote } from "./util.js";
import { loadRuns, select, renderRunsShell, renderRunPage, scheduleRender, openShard, openDrawer, closeDrawer, stopRun, runState } from "./run.js";
import { loadFleet, renderFleetShell, renderFleet, drain, wake, runDoctor } from "./fleet.js";
import { loadHistory, renderHistoryShell } from "./history.js";

// ------------------------------------------------------------------ routing

function routeOf(path) {
  if (path === "/fleet") return { route: "fleet" };
  if (path === "/history") return { route: "history" };
  const match = path.match(/^\/runs\/([^/]+)$/);
  if (match) return { route: "runs", run: decodeURIComponent(match[1]) };
  return { route: "runs" };
}

let shell = null;

function show(path, { push = false } = {}) {
  if (push && path !== location.pathname) history.pushState({}, "", path);
  const r = routeOf(path);
  S.route = r.route;
  closeDrawer();
  document.body.classList.remove("show-runs");
  for (const a of document.querySelectorAll("[data-tab]")) a.setAttribute("aria-current", a.dataset.tab === S.route ? "page" : "false");

  const page = $("page");
  if (shell !== S.route) {
    shell = S.route;
    if (S.route === "runs") renderRunsShell(page);
    else if (S.route === "fleet") renderFleetShell(page);
    else renderHistoryShell(page);
  }
  if (S.route === "runs") {
    if (r.run) {
      S.follow = false;
      select(r.run, { push: false });
    } else {
      S.follow = true;
      renderRunPage();
      loadRuns();
    }
  } else if (S.route === "fleet") {
    loadFleet();
  } else {
    loadHistory();
  }
  window.scrollTo(0, 0);
}

hooks.navigate = (path) => show(path, { push: true });
hooks.render = () => {
  if (S.route !== "runs") show(location.pathname);
  else renderRunPage();
};

// ------------------------------------------------------------------ theme

const themes = ["auto", "dark", "light"];
function applyTheme(t) {
  if (t === "auto") delete document.documentElement.dataset.theme;
  else document.documentElement.dataset.theme = t;
  $("theme").title = `Theme: ${t} (click to change)`;
  $("theme").innerHTML = `<span class="label">${t}</span>`;
  $("theme").setAttribute("aria-label", `Theme: ${t}`);
}
function currentTheme() {
  return document.documentElement.dataset.theme ?? "auto";
}
$("theme").addEventListener("click", () => {
  const next = themes[(themes.indexOf(currentTheme()) + 1) % themes.length];
  try { if (next === "auto") localStorage.removeItem("flock-theme"); else localStorage.setItem("flock-theme", next); } catch { /* private mode */ }
  applyTheme(next);
});
applyTheme(currentTheme());

// ------------------------------------------------------------------ start a run

let launchWatch = 0;

async function openStart() {
  let repos = [];
  try { repos = (await getJson("/api/history?limit=300")).repos || []; } catch { /* the field below still works */ }
  const current = S.model?.info?.repo;
  const first = current ?? repos[0]?.repo ?? "";
  $("drawer-title").innerHTML = `<h2>Start a run</h2><div class="sub">flock test in a repository on this machine; the page follows it</div>`;
  $("drawer-body").innerHTML = `<form class="form" id="start-form">
      <label>Repository
        ${repos.length ? `<select id="start-repo-pick">${repos.map((r) => `<option value="${esc(r.repo)}" ${r.repo === first ? "selected" : ""}>${esc(r.repoName)} · ${esc(r.repo)}</option>`).join("")}<option value="">Another path…</option></select>` : ""}
        <input type="text" id="start-repo" value="${esc(first)}" placeholder="/home/you/src/repo" ${repos.length ? "hidden" : ""} autocomplete="off" spellcheck="false">
      </label>
      <label>Where
        <span class="seg" role="group" id="start-mode">${S.config.modes.map((m) => `<button type="button" data-mode="${m}" aria-pressed="${m === "auto"}">${m}</button>`).join("")}</span>
      </label>
      <div class="faint" style="font-size:12.5px" id="start-mode-help"></div>
      <label>Runs <span id="start-cmd"></span></label>
      <div><button class="btn primary" type="submit">Start run</button></div>
      <div id="start-launches"></div>
    </form>`;
  openDrawer();
  const pick = $("start-repo-pick"), input = $("start-repo");
  let mode = "auto";
  const help = {
    auto: "The fleet when an agent is online, else the SSH hosts of hosts.json, else this machine.",
    fleet: "Only the fleet.",
    ssh: "Only the SSH hosts of hosts.json.",
    local: "Only this machine.",
  };
  const update = () => {
    $("start-cmd").innerHTML = copyBox(`cd ${input.value ? shellQuote(input.value) : "<repo>"} && ${S.config.testCommand[mode] ?? `flock test --${mode}`}`);
    $("start-mode-help").textContent = help[mode];
    for (const b of document.querySelectorAll("#start-mode [data-mode]")) b.setAttribute("aria-pressed", String(b.dataset.mode === mode));
  };
  pick?.addEventListener("change", () => {
    input.hidden = pick.value !== "";
    input.value = pick.value;
    if (!input.hidden) input.focus();
    update();
  });
  input.addEventListener("input", update);
  $("start-mode").addEventListener("click", (ev) => {
    const b = ev.target.closest("[data-mode]");
    if (b) { mode = b.dataset.mode; update(); }
  });
  $("start-form").addEventListener("submit", async (ev) => {
    ev.preventDefault();
    const btn = ev.submitter ?? ev.target.querySelector("[type=submit]");
    btn.disabled = true;
    try {
      const launch = await postJson("/api/runs", { repo: input.value.trim(), mode });
      toast(`Started flock test in ${launch.repo}`);
      watchLaunch(launch.id);
      closeDrawer();
      show("/", { push: true });
    } catch (err) {
      toast(`Could not start: ${err.message}`, { error: true, ms: 6000 });
      btn.disabled = false;
    }
  });
  update();
}

/** A start that fails before its run appears (no plan, no machine): show its output instead of silence. */
function watchLaunch(id) {
  clearInterval(launchWatch);
  const until = Date.now() + 90_000;
  launchWatch = setInterval(async () => {
    if (Date.now() > until) return clearInterval(launchWatch);
    let launches;
    try { launches = await getJson("/api/launches"); } catch { return; }
    const l = launches.find((x) => x.id === id);
    if (!l || l.running) return;
    clearInterval(launchWatch);
    if (l.exitCode === 0) return;
    $("drawer-title").innerHTML = `<h2>flock test ended with exit code ${esc(l.exitCode ?? "?")}</h2><div class="sub">${esc(l.repo)} · ${esc(l.mode)}</div>`;
    $("drawer-body").innerHTML = `<pre>${esc(l.tail.join("\n") || "(no output)")}</pre>`;
    openDrawer();
  }, 2000);
}

// ------------------------------------------------------------------ wiring

document.addEventListener("click", async (ev) => {
  const copy = ev.target.closest("[data-copy]");
  if (copy) {
    ev.preventDefault();
    const ok = await copyText(copy.dataset.copy);
    if (copy.tagName === "BUTTON" && copy.closest(".copy")) {
      const old = copy.textContent;
      copy.textContent = ok ? "Copied" : "Copy failed";
      copy.classList.toggle("done", ok);
      setTimeout(() => { copy.textContent = old; copy.classList.remove("done"); }, 1500);
    } else {
      toast(ok ? "Copied to the clipboard" : "Could not copy", { error: !ok });
    }
    return;
  }
  const nav = ev.target.closest("[data-nav]");
  if (nav && !ev.ctrlKey && !ev.metaKey && !ev.shiftKey && ev.button === 0) {
    ev.preventDefault();
    const path = nav.dataset.nav;
    const run = routeOf(path).run;
    if (run) { S.route = "runs"; if (shell !== "runs") show(path, { push: true }); else select(run); }
    else show(path, { push: true });
    return;
  }
  const runEl = ev.target.closest("[data-run]");
  if (runEl && !ev.ctrlKey && !ev.metaKey) {
    ev.preventDefault();
    if (shell !== "runs") show(`/runs/${encodeURIComponent(runEl.dataset.run)}`, { push: true });
    else select(runEl.dataset.run);
    return;
  }
  const shard = ev.target.closest("[data-shard]");
  if (shard) return openShard(shard.dataset.shard, Number(shard.dataset.attempt));
  const stop = ev.target.closest("[data-stop]");
  if (stop) return stopRun(stop.dataset.stop);
  const drainBtn = ev.target.closest("[data-drain]");
  if (drainBtn) {
    drainBtn.disabled = true;
    return drain(drainBtn.dataset.drain, drainBtn.dataset.on === "true");
  }
  const wakeBtn = ev.target.closest("[data-wake]");
  if (wakeBtn) {
    wakeBtn.disabled = true;
    return wake(wakeBtn.dataset.wake);
  }
  if (ev.target.closest("[data-doctor]")) return runDoctor();
  if (ev.target.closest("#open-runs")) {
    document.body.classList.add("show-runs");
    $("scrim").hidden = false;
  }
});

document.addEventListener("change", (ev) => {
  if (ev.target.id === "history-repo") {
    S.historyRepo = ev.target.value;
    loadHistory();
  }
});

$("drawer-close").addEventListener("click", closeDrawer);
$("scrim").addEventListener("click", () => { closeDrawer(); document.body.classList.remove("show-runs"); $("scrim").hidden = true; });
$("start-run").addEventListener("click", openStart);
document.addEventListener("keydown", (ev) => {
  if (ev.key === "Escape") { closeDrawer(); document.body.classList.remove("show-runs"); $("scrim").hidden = true; }
});
narrow.addEventListener("change", () => { if (S.route === "runs") scheduleRender(); });
window.addEventListener("popstate", () => show(location.pathname));

// ------------------------------------------------------------------ start

(async () => {
  try { S.config = { ...S.config, ...(await getJson("/api/config")) }; } catch { /* read-only defaults */ }
  $("start-run").hidden = !S.config.actions;
  $("locked").hidden = !S.config.locked;
  if (S.route === "fleet") renderFleet();
  else if (S.route === "runs") renderRunPage();
})();

show(location.pathname);
loadRuns();
setInterval(loadRuns, 3000);
setInterval(loadFleet, 3000);
setInterval(loadHistory, 15000);
setInterval(() => { if (S.route === "runs" && S.model && runState(S.model) === "running" && !document.body.classList.contains("offline")) scheduleRender(); }, 1000);
