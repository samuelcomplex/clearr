// Real-browser UI tests: the app runs against the demo household (fake Jellyfin/Sonarr/Radarr, dry run),
// and every page is opened on a desktop and a phone, checked for script errors, layout and accessibility.
// Run: npx playwright install chromium && npm run test:browser
import { defineConfig, devices } from "@playwright/test";

// Lets a machine without Playwright's own browser download point at another Chromium.
const launchOptions = process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH, args: ["--no-sandbox"] } : {};

export default defineConfig({
  testDir: "tests/browser",
  // The tests change the demo's state (let go, settings) and put it back, so they run one at a time.
  workers: 1,
  fullyParallel: false,
  forbidOnly: !!process.env.CI,
  retries: 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: { baseURL: "http://127.0.0.1:6567", trace: "retain-on-failure", screenshot: "only-on-failure", launchOptions },
  projects: [
    { name: "desktop", use: { ...devices["Desktop Chrome"], launchOptions } },
    { name: "phone", use: { ...devices["Pixel 7"], launchOptions } },
  ],
  webServer: {
    command: "dotnet run --project tools/Demo",
    url: "http://127.0.0.1:6567/ping",
    reuseExistingServer: !process.env.CI,
    timeout: 240_000,
  },
});
