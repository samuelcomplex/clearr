// UI smoke test: mounts the shared Clearr UI (as the app and as the plugin) in a simulated browser,
// opens every page against canned API answers, and fails on any script error.
import { readFileSync, existsSync } from "node:fs";
import { JSDOM } from "jsdom";

const uiDir = new URL("../../src/Clearr.Core/ui/", import.meta.url);
const ui = readFileSync(new URL("clearr-ui.js", uiDir), "utf8");
const en = JSON.parse(readFileSync(new URL("lang-en.json", uiDir), "utf8"));
const sv = JSON.parse(readFileSync(new URL("lang-sv.json", uiDir), "utf8"));
let failures = 0;
const check = (ok, what) => { console.log((ok ? "PASS " : "FAIL ") + "[ui] " + what); if (!ok) failures++; };

const user = (status, extra = {}) => ({ userId: "u1", userName: "Anna <b>", status, watched: 2, total: 4, partial: 0, flags: [], ...extra });
const answers = {
  status: { version: "0.2.0", configured: true, showsMode: "DryRun", moviesMode: "Delete", passwordRequired: false, authenticated: true, nextShowsRun: "2026-11-27T04:00:00", nextMoviesRun: null, language: "", notice: { code: "notice.upgraded", args: { from: 1, to: 2, file: "settings.v1.bak.json" } }, problems: [{ at: "2026-11-29T04:00:00Z", firstAt: "2026-11-28T04:00:00Z", count: 2, message: { code: "problem.runFailed", args: { scope: { code: "scope.movies", args: {} }, error: "Radarr: can't connect <b>x</b>" } } }], https: { active: false } },
  report: {
    graceDays: 7,
    leaving: [
      { kind: "Season", id: "se9", showId: "s9", title: "Leaving Show", seasonName: "Season 2", until: "2026-12-05", reason: { code: "reason.grace", args: { until: "2026-12-05" } } },
      { kind: "Movie", id: "m9", title: "Leaving Movie", year: 2018, until: null, reason: { code: "reason.ready", args: { names: "Anna" } } },
      { kind: "Show", id: "s8", title: "Big Show", until: null, reason: { code: "reason.ready", args: { names: "Anna" } }, held: { code: "outcome.overLimit", args: { gb: 20 } } },
    ],
    generatedAt: "2026-11-26T10:00:00Z", trackedUsers: ["Anna"], sonarrConnected: true, radarrConnected: true, warnings: [], directDelete: false,
    shows: [{ showId: "s1", name: "<img src=x onerror=alert(1)>", status: "Ended", episodeCount: 4, kept: false, managed: true, via: "Sonarr", eligible: true, reason: "Finished by Anna", reasonMsg: { code: "reason.ready", args: { names: "Anna" } },
      users: [user("Finished")], seasons: [{ seasonId: "se1", number: 1, name: "Season 1", episodeCount: 4, kept: false, eligible: true, reason: "Finished by Anna", reasonMsg: { code: "reason.ready", args: { names: "Anna" } }, users: [user("Finished")] }] }],
    movies: [{ movieId: "m1", name: "Movie", year: 2020, requestedBy: [{ name: "Bjorn <i>", finished: true }], kept: false, managed: true, via: "Radarr", eligible: false, reason: "Waiting on Anna (0/1, sampled)", reasonMsg: { code: "reason.waiting", args: { people: [{ name: "Anna", watched: 0, total: 1, flags: ["Sampled"] }] } }, users: [user("InProgress", { flags: ["Sampled"] })] }, { movieId: "m2", name: "Kids Movie", year: 2019, kept: true, keptBy: "Root folder", managed: true, via: "Radarr", eligible: false, reason: "Kept", reasonMsg: { code: "reason.kept", args: {} }, users: [] }],
  },
  history: [
    { date: "2026-11-25T04:00:00Z", action: "WouldDelete", kind: "Season", title: "Show", seasonName: "Season 1", bytes: 3221225472, detail: "Finished by Anna", parts: [{ code: "reason.ready", args: { names: "Anna" } }] },
    { date: "2026-11-20T04:00:00Z", action: "Deleted", kind: "Movie", title: "Old entry", bytes: 1073741824, detail: "From before translations" },
  ],
  settings: { settings: { showsMode: "DryRun", moviesMode: "Delete", language: "", sonarr: { url: "", apiKey: "" }, radarr: { url: "", apiKey: "" }, jellyfin: { url: "", apiKey: "" }, https: { enabled: false, port: 8586 }, excludedUserIds: ["x3", "gone"], excludedRootFolders: ["/KIDS"], notifications: { ntfyUrl: "" }, debugLogging: true }, hasPassword: false, apiKey: "k" },
  users: [{ id: "u1", name: "Anna" }, ...Array.from({ length: 24 }, (_, i) => ({ id: "x" + i, name: "Guest " + String(i).padStart(2, "0") }))],
  letgo: { ok: true },
  backups: [{ name: "clearr_backup_scheduled_2026-11-30_04-00-00.json", kind: "scheduled", created: "2026-11-30T04:00:00Z", size: 2048 }],
  "settings/defaults": { graceDays: 7, inactiveDays: 30, sampledMaxEpisodes: 3, abandonedUsersBlockCleanup: true, keepTag: "keep", keepFavorites: true, leavingSoonCollection: false, leavingSoonName: "Leaving soon", confirmLetGo: true, excludedUserIds: [] },
  tags: { sonarr: ["keep", "4K", "daily"], radarr: ["4k", "kids"] },
  rootfolders: { sonarr: ["/tv/", "/kids/"], radarr: ["/movies"] },
  "logs?lines=1000": { files: [{ name: "clearr.txt", size: 2048 }], lines: ["2026-11-26 10:00:00.000|Warn|Engine|Sonarr <script>bad()</script> slow", "   at Something.Trace()"] },
};

// [host, browser language, Jellyfin's language (plugin only), language expected]
for (const [host, lang, jf, expect] of [["app", "en-US", null, "en"], ["plugin", "sv-SE", "en-GB", "en"], ["app", "sv-SE", null, "sv"], ["plugin", "en-US", "sv", "sv"], ["plugin", "sv-SE", "de", "en"]]) {
  const dom = new JSDOM("<!DOCTYPE html><div id=root></div>", { runScripts: "outside-only", url: "http://clearr.test/" });
  const w = dom.window;
  Object.defineProperty(w.navigator, "languages", { value: [lang] });
  // The UI fetches lang-<code>.json next to itself.
  w.fetch = (url) => {
    const name = String(url).split("/").pop();
    const file = new URL(name, uiDir);
    return Promise.resolve(existsSync(file) ? { ok: true, json: () => Promise.resolve(JSON.parse(readFileSync(file, "utf8"))) } : { ok: false, json: () => Promise.resolve({}) });
  };
  const L = expect === "sv" ? sv : en;
  const tag = `${host} (browser ${lang}${jf ? ", Jellyfin " + jf : ""})`;
  const errors = [];
  w.addEventListener("error", (e) => errors.push(e.message));
  w.eval(ui);
  const calls = [];
  const bodies = {};
  const api = (path, method, body) => { calls.push(path); if (body !== undefined) bodies[path] = body; return path in answers ? Promise.resolve(JSON.parse(JSON.stringify(answers[path]))) : Promise.reject(new Error("unexpected " + path)); };
  const root = w.document.getElementById("root");
  const mounted = w.ClearrUI.mount(root, { host, api, language: jf || undefined });
  await mounted.ready;
  const pages = host === "app" ? ["shows", "movies", "history", "settings", "logs"] : ["shows", "movies", "history", "settings"];
  const seen = {};
  for (const p of pages) {
    mounted.show(p);
    await new Promise((r) => setTimeout(r, 20));
    seen[p] = { text: root.textContent, imgs: root.querySelectorAll("[data-el=list] img").length, deleteHidden: root.querySelector("[data-el=deleteNow]").classList.contains("cl-hidden") };
  }

  const text = root.textContent;
  check(errors.length === 0 && !calls.some((c) => !(c in answers)), `${tag}: every page opens without errors (${calls.length} API calls)`);
  check(seen.shows.imgs === 0 && seen.shows.text.includes("<img src=x onerror=alert(1)>") && seen.shows.text.includes("Anna <b>"), `${tag}: names containing HTML are shown as text, not run`);
  check(text.includes(L["notice.upgraded"].replace("{from}", "1").replace("{to}", "2").replace("{file}", "settings.v1.bak.json")), `${tag}: settings notice shown in the banner, translated`);
  check(text.includes(L["action.WouldDeleteHistory"]) && text.includes("3.0 GB") && text.includes("From before translations"), `${tag}: history lists entries in the language, older untranslated ones as they were`);
  check(seen.shows.text.includes(L["reason.ready"].replace("{names}", "Anna")) && seen.movies.text.includes(L["reason.waiting"].replace("{people}", "Anna (0/1, " + L["flagInline.Sampled"] + ")")), `${tag}: reasons rendered from codes`);
  check(seen.shows.deleteHidden && !seen.movies.deleteHidden && seen.shows.text.includes(L["modeFor.shows"].replace("{mode}", L["modeName.DryRun"])) && seen.movies.text.includes(L["modeFor.movies"].replace("{mode}", L["modeName.Delete"])), `${tag}: each page follows its own mode (shows Dry run: no delete button; movies Delete: button shown)`);
  check(text.includes(L["nav.settings"]) && !(expect === "sv" && text.includes("Remove finished seasons")) && !(expect === "en" && text.includes("Ta bort färdigsedda säsonger")), `${tag}: page text is in the right language`);
  check(text.includes(L["stats.total"].replace("{count}", "1").replace("{size}", "1.0 GB")) && text.includes(L["stats.droppedBy"].replace("{count}", "1")) && text.includes("Movie (2020)"), `${tag}: statistics on the History page (total freed, most dropped)`);
  const pick = root.querySelector('[data-el="addIgnored"]');
  const listed = [...root.querySelectorAll(".cl-ignored li")].map((li) => li.querySelector("span").textContent);
  const ok1 = pick && pick.options.length === 25 && listed.length === 2 && listed[0] === "Guest 03" && listed[1].includes("gone");
  pick.value = "u1"; pick.dispatchEvent(new w.Event("change"));
  root.querySelector('.cl-unignore[data-id="gone"]').click();
  root.querySelector('[data-page="settings"] form').dispatchEvent(new w.Event("submit", { cancelable: true }));
  await new Promise((r) => setTimeout(r, 20));
  const saved = bodies.settings && bodies.settings.settings.excludedUserIds;
  check(ok1 && saved && saved.join() === "x3,u1", `${tag}: ignored users: listed with remove buttons, added from a drop-down, saved`);
  check(seen.movies.text.includes(L["requested.by"] + " Bjorn <i>") && text.includes(L["stats.requestsLine"].replace("{name}", "Bjorn <i>").replace("{count}", "1").replace("{finished}", "1")), `${tag}: who requested it, on the item and in Statistics`);
  const kt = root.querySelector('input[name="keepTag"]');
  kt.value = "keep, k"; kt.dispatchEvent(new w.Event("input"));
  const sugg = [...kt.parentNode.querySelectorAll(".cl-suggest-item")].map((b) => b.getAttribute("data-tag"));
  kt.parentNode.querySelector('.cl-suggest-item[data-tag="kids"]').dispatchEvent(new w.MouseEvent("mousedown", { bubbles: true }));
  check(sugg.join() === "4K,kids" && kt.value === "keep, kids", `${tag}: tag suggestions from Sonarr and Radarr complete the last tag`);
  const tip = root.querySelector('input[name="leavingSoonCollection"]').closest("label").querySelector(".cl-info");
  check(tip && tip.getAttribute("data-tip") === L["leaving.how"] && tip.getAttribute("tabindex") === "0", `${tag}: Leaving soon explains itself on hover or tap`);
  const box = root.querySelector('input[name="deleteShows"]');
  const before = box.checked;
  box.closest("label").querySelector(".cl-info").dispatchEvent(new w.MouseEvent("click", { bubbles: true, cancelable: true }));
  const tips = [...root.querySelectorAll(".cl-info")].map((x) => x.getAttribute("data-tip"));
  check(box.checked === before && tips.length >= (host === "app" ? 19 : 18) && tips.every((x) => x && !x.startsWith("tip.")) && tips.includes(L["tip.abandoned"]), `${tag}: ⓘ on the settings, translated; tapping one doesn't tick its box`);
  check(seen.shows.text.includes(L["leaving.title"]) && seen.shows.text.includes("Leaving Show – Season 2") && seen.shows.text.includes(L["leaving.after"].replace("{date}", "2026-12-05")) && !seen.shows.text.includes("Leaving Movie")
    && seen.movies.text.includes("Leaving Movie (2018)") && seen.movies.text.includes(L["leaving.next"]) && !seen.movies.text.includes("Leaving Show"), `${tag}: Leaving soon on the Shows and Movies pages, each with its own items and when they go`);
  check(seen.shows.text.includes(L["leaving.needsOk"]) && seen.shows.text.includes(L["outcome.overLimit"].replace("{gb}", "20")), `${tag}: Leaving soon marks what's bigger than the per-run limit as needing your OK, and says why`);
  const rootKept = [...root.querySelectorAll('.cl-keep[data-id="m2"]')];
  check(seen.movies.text.includes(L["keep.keptBy"].replace("{by}", L["keptBy.Root folder"])) && rootKept.length === 1 && !rootKept[0].disabled && rootKept[0].getAttribute("data-keep") === "true", `${tag}: something kept by its root folder can still get a Keep of its own`);
  {
    mounted.show("shows");
    answers.report.graceDays = 0;
    root.querySelector("[data-el=refresh]").click();
    await new Promise((r) => setTimeout(r, 30));
    const hiddenWithoutGrace = !root.querySelector(".cl-leaving");
    answers.report.graceDays = 7;
    root.querySelector("[data-el=refresh]").click();
    await new Promise((r) => setTimeout(r, 30));
    const keepBtn = root.querySelector('[data-el=leaving] .cl-keep[data-id="se9"]');
    keepBtn.click();
    await new Promise((r) => setTimeout(r, 30));
    check(hiddenWithoutGrace && keepBtn.getAttribute("data-kind") === "season" && calls.includes("keep"), `${tag}: Leaving soon is hidden without a grace period, and Keep works from it`);
  }
  mounted.show("movies");
  await new Promise((r) => setTimeout(r, 20));
  const tick = () => new Promise((r) => setTimeout(r, 20));
  const letGoClick = () => root.querySelector('.cl-letgo[data-id="m2"]').click();
  const letGoCalls = () => calls.filter((c) => c === "letgo").length;
  letGoClick();
  let modal = root.querySelector(".cl-modal");
  const explains = modal && modal.textContent.includes("Kids Movie") && modal.textContent.includes(L["letgo.dialogBody"].split("\n\n")[0]);
  modal.querySelector('[data-answer="cancel"]').click();
  await tick();
  const cancelled = letGoCalls() === 0 && !root.querySelector(".cl-modal");
  letGoClick();
  modal = root.querySelector(".cl-modal");
  modal.querySelector('input[value="session"]').checked = true;
  modal.querySelector('[data-answer="ok"]').click();
  await tick();
  const first = letGoCalls() === 1 && bodies.letgo.id === "m2" && bodies.letgo.letGo === true && bodies.letgo.dontAskAgain === false;
  letGoClick();
  await tick();
  const noSecondDialog = !root.querySelector(".cl-modal") && letGoCalls() === 2;
  check(explains && cancelled && first && noSecondDialog, `${tag}: Let go asks first and explains itself; Cancel does nothing; "not again this session" stops asking`);
  // Settings sub-pages
  mounted.show("settings/viewers");
  await tick();
  const visible = [...root.querySelectorAll(".cl-sub")].filter((d) => !d.classList.contains("cl-hidden")).map((d) => d.getAttribute("data-sub"));
  const subs = [...root.querySelectorAll("[data-sub-link]")].map((b) => b.getAttribute("data-sub-link"));
  check(visible.join() === "viewers" && subs.join() === (host === "app" ? "connections,cleanup,keeping,viewers,notifications,general,backup" : "connections,cleanup,keeping,viewers,notifications,backup")
    && root.querySelector('input[name="inactiveDays"]').closest(".cl-sub").getAttribute("data-sub") === "viewers", `${tag}: settings split into sub-pages; one shows at a time`);
  root.querySelector('input[name="inactiveDays"]').value = "99";
  root.querySelector('input[name="graceDays"]').value = "42";
  root.querySelector('[data-reset="viewers"]').click();
  let rd = root.querySelector(".cl-modal");
  const resetExplains = rd && rd.textContent.includes(L["sub.viewers"]);
  rd.querySelector('[data-answer="ok"]').click();
  await tick();
  const inactiveReset = root.querySelector('input[name="inactiveDays"]').value === "30" && root.querySelector('input[name="graceDays"]').value === "42";
  root.querySelector('[data-page="settings"] form').dispatchEvent(new w.Event("submit", { cancelable: true }));
  await tick();
  check(resetExplains && inactiveReset && bodies.settings.backupFirst === true && bodies.settings.settings.inactiveDays === 30 && bodies.settings.settings.excludedUserIds.length === 0,
    `${tag}: Reset to defaults only resets its own page, asks first, and saving makes a backup first`);
  mounted.show("settings/backup");
  await tick();
  check(root.querySelector('[data-el="saveRow"]').classList.contains("cl-hidden") && root.querySelector('[data-backup-restore="clearr_backup_scheduled_2026-11-30_04-00-00.json"]') !== null
    && root.textContent.includes(L["backups.kind.scheduled"]), `${tag}: Backup page lists the backups with Restore, Download and Delete`);
  const prob = root.querySelector('[data-el="problems"]');
  check(!prob.classList.contains("cl-hidden") && prob.textContent.includes(L["problem.runFailed"].replace("{scope}", L["scope.movies"]).replace("{error}", "Radarr: can't connect <b>x</b>")) && prob.querySelector("b") === null && prob.textContent.includes(L["problems.times"].replace("{count}", "2")), `${tag}: problems shown at the top, translated, as text`);
  check(root.querySelectorAll(".cl-root").length === 3 && [...root.querySelectorAll(".cl-root")].find((x) => x.value === "/kids/").checked && root.querySelector('[data-el="testNotify"]') !== null && root.querySelector('[data-el="exportBackup"]') !== null, `${tag}: root folders listed (the left-out one ticked), notification test and backup buttons`);
  if (host === "app") {
    check(root.querySelector('[data-page="logs"]') && text.includes("Sonarr <script>bad()</script> slow") && root.querySelector("script") === null, "app: Logs page shows lines as text");
    check(root.querySelector('a[href="api/logs/clearr.txt"]') !== null && root.querySelector('input[name="debugLogging"]').checked, "app: log download link and Debug logging setting");
  } else {
    check(root.querySelector('[data-page="logs"]') === null && root.querySelector('input[name="debugLogging"]') === null && !calls.includes("logs?lines=1000"), "plugin: no Logs page or Debug option (Jellyfin has its own logs)");
    check(root.querySelector('select[name="language"]') === null, "plugin: no Language setting (it follows Jellyfin)");
    check(root.querySelector('input[name="allowDirectDelete"]') !== null && root.querySelector('input[name="jellyfin.url"]') === null, "plugin: Jellyfin fallback shown, Jellyfin connection hidden");
  }
}

// Every language has every key, with the same {placeholders} as English.
const placeholders = (s) => (s.match(/\{\w+\}/g) || []).sort().join(",");
const problems = Object.keys(en).filter((k) => !(k in sv) || placeholders(en[k]) !== placeholders(sv[k]));
check(problems.length === 0 && Object.keys(sv).every((k) => k in en), "Swedish has every English key with the same placeholders" + (problems.length ? ": " + problems.join(", ") : ""));
check(en["modeNote.safe"].endsWith("Use {keep} to protect something."), 'Mode note reads "Use Keep to protect something."');

process.exit(failures ? 1 : 0);
