// The pictures of docs/ui.md, for demo.sh:   node shots.mjs <url flock ui printed> <out-dir> <live|network|fleet|failed|history>...
import { createRequire } from "node:module";
const { chromium } = createRequire(import.meta.url)("playwright"); // require() looks at NODE_PATH, import does not

const [url, out, ...names] = process.argv.slice(2);
const base = new URL(url).origin;
const laptop = { viewport: { width: 1440, height: 894 } };
const phone = { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 2 };
const pictures = {
  live: { file: "run-live-dark", path: "/", theme: "dark", ...laptop },
  network: { file: "run-network-dark", path: "/", theme: "dark", ...laptop, fullPage: true },
  fleet: { file: "fleet-light", path: "/fleet", theme: "light", ...laptop, fullPage: true, settle: 12000 }, // rates need two readings
  failed: { file: "run-failed-phone-light", path: "/", theme: "light", ...phone, settle: 3000 },
  history: { file: "history-dark", path: "/history", theme: "dark", ...laptop, fullPage: true },
};
const browser = await chromium.launch(process.env.FLOCK_UI_CHROME ? { executablePath: process.env.FLOCK_UI_CHROME } : {});
for (const name of names) {
  const { file, path, theme, settle = 2500, fullPage = false, ...device } = pictures[name];
  const context = await browser.newContext({ ...device, colorScheme: theme });
  const page = await context.newPage();
  await page.goto(url, { waitUntil: "load" }); // its ?token= unlocks the buttons
  await page.goto(base + path, { waitUntil: "domcontentloaded" });
  await page.waitForTimeout(settle);
  await page.screenshot({ path: `${out}/${file}.png`, fullPage });
  await context.close();
}
await browser.close();
