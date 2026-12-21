// Screenshots of flock ui for docs/ui.md and reviews: every page in both themes, at laptop and phone width.
//   node sandbox/ui/shots.mjs <url flock ui printed> <out-dir> [path ...]     (needs the playwright package: npm i playwright)
// The URL's ?token= unlocks the page's actions (Start run, Stop, Drain, doctor) for the screenshots.
// Default paths: /, /fleet, /history. Prints console errors, failed requests and pages wider than the screen, and
// exits 1 when there were any.
import { chromium } from "playwright";
import { mkdirSync } from "node:fs";

const [url = "http://localhost:5280", out = "shots", ...paths] = process.argv.slice(2);
const base = new URL(url).origin;
const pages = paths.length ? paths : ["/", "/fleet", "/history"];
mkdirSync(out, { recursive: true });

const sizes = [
  { name: "laptop", viewport: { width: 1440, height: 900 } },
  { name: "phone", viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 2 },
];
const themes = ["light", "dark"];
let problems = 0;

// FLOCK_UI_CHROME: a Chromium (headless shell) to use instead of the one this playwright version downloads.
const browser = await chromium.launch(process.env.FLOCK_UI_CHROME ? { executablePath: process.env.FLOCK_UI_CHROME } : {});
for (const size of sizes) {
  for (const theme of themes) {
    const context = await browser.newContext({ ...size, colorScheme: theme });
    const page = await context.newPage();
    if (new URL(url).searchParams.has("token")) await page.goto(url, { waitUntil: "load" });
    page.on("console", (m) => { if (m.type() === "error") { problems++; console.log(`console error (${size.name}/${theme}): ${m.text()}`); } });
    page.on("pageerror", (e) => { problems++; console.log(`page error (${size.name}/${theme}): ${e.message}`); });
    // ERR_ABORTED: a request the next goto cancelled, not a failure.
    page.on("requestfailed", (r) => { if (!r.url().includes("/stream") && r.failure()?.errorText !== "net::ERR_ABORTED") { problems++; console.log(`request failed: ${r.url()} ${r.failure()?.errorText}`); } });
    for (const path of pages) {
      await page.goto(base + path, { waitUntil: "domcontentloaded" });
      // FLOCK_UI_WAIT: milliseconds to let a page settle (live rates need two readings 5 s apart).
      await page.waitForTimeout(Number(process.env.FLOCK_UI_WAIT ?? (path.startsWith("/fleet") ? 3500 : 2200)));
      // FLOCK_UI_CLICK: a selector to click before the screenshot (e.g. "[data-doctor]"), then wait for it to settle.
      if (process.env.FLOCK_UI_CLICK && await page.$(process.env.FLOCK_UI_CLICK)) {
        await page.click(process.env.FLOCK_UI_CLICK);
        await page.waitForTimeout(Number(process.env.FLOCK_UI_CLICK_WAIT ?? 6000));
      }
      const [scroll, inner] = await page.evaluate(() => [document.documentElement.scrollWidth, window.innerWidth]);
      if (scroll > inner) { problems++; console.log(`${path} (${size.name}/${theme}) is ${scroll - inner}px wider than the screen`); }
      const name = `${(path.replace(/[^a-z0-9]+/gi, "-").replace(/^-|-$/g, "") || "run")}-${size.name}-${theme}.png`;
      await page.screenshot({ path: `${out}/${name}`, fullPage: true });
      console.log(`${out}/${name}`);
    }
    await context.close();
  }
}
await browser.close();
process.exit(problems ? 1 : 0);
