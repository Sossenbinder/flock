// The page's shared state. app.js owns routing and fills in navigate().

export const S = {
  config: { actions: false, modes: ["auto", "fleet", "ssh", "local"], testCommand: {} },
  route: "runs",        // "runs", "fleet" or "history"
  runs: { active: [], recent: [] },
  selected: null,       // run id on the runs page
  follow: true,         // "/": jump to the newest active run
  model: null,
  source: null,
  failures: null,       // the open run's /api/runs/{id}/failures, with .sig
  fleet: null,          // last /api/fleet
  doctor: null,         // last doctor report (or { running: true } / { error })
  history: null,        // last /api/history
  historyRepo: "",
  rates: null,          // machine -> traffic rates, polled during a live fleet run
};

export const hooks = {
  navigate: (path) => { location.href = path; },
  render: () => {},
};
