import { test, expect } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";

const pages = ["shows", "movies", "history", "settings/connections", "settings/cleanup", "settings/keeping", "settings/viewers", "settings/notifications", "settings/general", "settings/backup", "logs"];

// Fails the test on any script error or console error the page produces.
function watchErrors(page) {
  const errors = [];
  page.on("pageerror", (e) => errors.push("pageerror: " + e.message));
  page.on("console", (m) => { if (m.type() === "error") errors.push("console: " + m.text()); });
  return errors;
}

async function open(page, hash) {
  await page.goto("/#" + hash);
  await expect(page.locator("#app")).toBeVisible();
  // Wait for the page's own content, not just the shell.
  await page.waitForFunction(() => !document.querySelector("#root")?.textContent?.includes("Loading"), null, { timeout: 15_000 });
}

async function noSidewaysScroll(page, where) {
  const { scroll, width } = await page.evaluate(() => ({ scroll: document.documentElement.scrollWidth, width: window.innerWidth }));
  expect(scroll, `${where}: page wider than the screen`).toBeLessThanOrEqual(width + 1);
}

for (const p of pages) {
  test(`${p}: opens without errors, fits the screen, passes accessibility checks`, async ({ page }) => {
    const errors = watchErrors(page);
    await open(page, p);
    await noSidewaysScroll(page, p);
    const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    const bad = result.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
    expect(bad.map((v) => `${v.id} (${v.impact}): ${v.help} — ${v.nodes.slice(0, 3).map((n) => n.target.join(" ")).join(", ")}`), "accessibility problems").toEqual([]);
    expect(errors).toEqual([]);
  });
}

test("settings sub-pages can be reached on every screen size", async ({ page, isMobile }) => {
  await open(page, "settings/connections");
  for (const sub of ["cleanup", "keeping", "backup"]) {
    // Desktop: the sidebar links. Phone: the sidebar's links are hidden, so the tabs above the page take over.
    const link = isMobile ? page.locator(`[data-sub-link="${sub}"]`) : page.locator(`#settingsSubs [data-page="settings/${sub}"]`);
    await expect(link).toBeVisible();
    await link.click();
    await expect(page).toHaveURL(new RegExp(`#settings/${sub}$`));
  }
});

test("Let go asks first, the dialog fits the screen and is keyboard friendly, and undo works", async ({ page }) => {
  const errors = watchErrors(page);
  await open(page, "movies");
  const row = page.locator("[data-el=list] > *", { hasText: "Little Lanterns" }).first();
  await expect(row).toContainText(/root folder/i);
  await row.locator('.cl-letgo[data-letgo="true"]').click();

  const dialog = page.getByRole("dialog");
  await expect(dialog).toBeVisible();
  await expect(dialog).toContainText("Little Lanterns");
  const box = await dialog.boundingBox();
  const vp = page.viewportSize();
  expect(box.x >= 0 && box.y >= 0 && box.x + box.width <= vp.width && box.y + box.height <= vp.height, "dialog inside the screen").toBe(true);
  // Focus starts inside and stays inside while tabbing.
  for (let i = 0; i < 8; i++) {
    expect(await page.evaluate(() => !!document.activeElement?.closest(".cl-modal")), `focus inside the dialog after ${i} tabs`).toBe(true);
    await page.keyboard.press("Tab");
  }
  // Escape cancels and changes nothing.
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
  await expect(row.locator('.cl-letgo[data-letgo="true"]')).toBeVisible();

  // Let go for this session only, then undo.
  await row.locator('.cl-letgo[data-letgo="true"]').click();
  await dialog.locator('input[name="cl-letgo-skip"][value="session"]').check();
  await dialog.locator('[data-answer="ok"]').click();
  await expect(row.locator('.cl-letgo[data-letgo="false"]')).toBeVisible();
  await row.locator('.cl-letgo[data-letgo="false"]').click();
  await expect(row.locator('.cl-letgo[data-letgo="true"]')).toBeVisible();
  expect(errors).toEqual([]);
});

test("help tips open on hover and keyboard focus and stay on the screen", async ({ page }) => {
  await open(page, "settings/cleanup");
  const tips = page.locator(".cl-info:visible");
  const n = await tips.count();
  expect(n).toBeGreaterThan(0);
  const vp = page.viewportSize();
  for (let i = 0; i < n; i++) {
    const tip = tips.nth(i);
    await tip.scrollIntoViewIfNeeded();
    await tip.focus();
    await tip.hover();
    // The tip is a CSS ::after box; measure where it ends up.
    const r = await tip.evaluate((el) => {
      const s = getComputedStyle(el, "::after");
      const b = el.getBoundingClientRect();
      const w = parseFloat(s.width);
      const left = s.position === "fixed" ? parseFloat(s.left) : s.left === "auto" ? b.right - parseFloat(s.right) - w : b.left + parseFloat(s.left);
      return { content: s.content, left, right: left + w };
    });
    expect(r.content.length, `tip ${i} has text`).toBeGreaterThan(2);
    expect(r.left >= 0 && r.right <= vp.width, `tip ${i} inside the screen (${Math.round(r.left)}–${Math.round(r.right)} of ${vp.width})`).toBe(true);
  }
});
