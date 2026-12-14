// Property-based test of the UI's escaping: show and movie names, user names, tags, reasons and errors all come
// from Jellyfin, Sonarr, Radarr and Seerr, so any of them could contain HTML. fast-check generates thousands of
// such strings (mixed with HTML and attribute fragments) and renders the Shows, Movies and History pages with them;
// nothing may turn into markup, and every name must show exactly as written.
import { readFileSync, existsSync } from "node:fs";
import { JSDOM } from "jsdom";
import fc from "fast-check";

const uiDir = new URL("../../src/Clearr.Core/ui/", import.meta.url);
const ui = readFileSync(new URL("clearr-ui.js", uiDir), "utf8");
const RUNS = Number(process.env.FC_RUNS || 300);

// Strings that are mostly hostile: HTML, attribute breakouts, entities, quotes and ordinary text, in any mix.
const fragment = fc.oneof(
  fc.constantFrom("<img src=x onerror=alert(1)>", "<script>pwn()</script>", "\"><b data-pwn>", "'><i data-pwn>", "<svg onload=pwn()>",
    "&lt;", "&amp;", "&#60;", "{names}", "{0}", "</td></tr></table>", "<a href=javascript:pwn()>", "`${x}`", "‮", "😀"),
  fc.string({ maxLength: 12 }),
  fc.string({ unit: "grapheme", maxLength: 6 }),
);
const nasty = fc.array(fragment, { minLength: 1, maxLength: 5 }).map((a) => a.join("")).filter((s) => s.trim().length > 0);

const user = (name, status) => ({ userId: "u-" + name.length, userName: name, status, watched: 2, total: 4, partial: 0, flags: status === "InProgress" ? ["Sampled"] : [] });

function world({ show, season, movie, person, tag, error }) {
  return {
    status: { version: "0.2.0", configured: true, showsMode: "Delete", moviesMode: "Delete", passwordRequired: false, authenticated: true, language: "",
      problems: [{ at: "2026-11-29T04:00:00Z", firstAt: "2026-11-29T04:00:00Z", count: 1, message: { code: "problem.runFailed", args: { scope: { code: "scope.movies", args: {} }, error } } }], https: { active: false } },
    report: {
      graceDays: 7, generatedAt: "2026-11-26T10:00:00Z", trackedUsers: [person], sonarrConnected: true, radarrConnected: true, warnings: [error], directDelete: false,
      leaving: [{ kind: "Season", id: "se1", showId: "s1", title: show, seasonName: season, until: "2026-12-05", reason: { code: "reason.grace", args: { until: "2026-12-05" } } },
        { kind: "Movie", id: "m1", title: movie, year: 2020, until: null, reason: { code: "reason.ready", args: { names: person } } }],
      shows: [{ showId: "s1", name: show, status: "Ended", episodeCount: 4, kept: true, keptBy: "Sonarr tag " + tag, managed: true, via: "Sonarr", eligible: false,
        reason: "x", reasonMsg: { code: "reason.keptArrTagNamed", args: { app: "Sonarr", tag } }, users: [user(person, "Finished")],
        seasons: [{ seasonId: "se1", number: 1, name: season, episodeCount: 4, kept: false, eligible: true, reason: "x", reasonMsg: { code: "reason.ready", args: { names: person } }, users: [user(person, "Finished")] }] }],
      movies: [{ movieId: "m1", name: movie, year: 2020, requestedBy: [{ name: person, finished: false }], kept: false, managed: true, via: "Radarr", eligible: false,
        reason: "x", reasonMsg: { code: "reason.waiting", args: { people: [{ name: person, watched: 0, total: 1, flags: ["Sampled"] }] } }, users: [user(person, "InProgress")] }],
    },
    history: [{ date: "2026-11-25T04:00:00Z", action: "Deleted", kind: "Season", title: show, seasonName: season, bytes: 3221225472, detail: error,
      parts: [{ code: "reason.ready", args: { names: person } }, { code: "outcome.requestedBy", args: { names: person } }] }],
  };
}

// Anything that would only exist if a string had become markup.
function injected(root) {
  for (const el of root.querySelectorAll("*")) {
    if (["SCRIPT", "IMG", "IFRAME", "OBJECT", "EMBED"].includes(el.tagName) || el.hasAttribute("data-pwn")) return el.outerHTML.slice(0, 120);
    for (const a of el.attributes) {
      if (/^on/i.test(a.name)) return el.outerHTML.slice(0, 120);
      if ((a.name === "href" || a.name === "src") && /^\s*javascript:/i.test(a.value)) return el.outerHTML.slice(0, 120);
    }
  }
  return null;
}

const tick = (w) => new Promise((r) => w.setTimeout(r, 0));
const settle = async (w) => { for (let i = 0; i < 6; i++) await tick(w); };

async function render(data, host) {
  const dom = new JSDOM("<!DOCTYPE html><div id=root></div>", { runScripts: "outside-only", url: "http://clearr.test/" });
  const w = dom.window;
  w.fetch = (url) => {
    const file = new URL(String(url).split("/").pop(), uiDir);
    return Promise.resolve(existsSync(file) ? { ok: true, json: () => Promise.resolve(JSON.parse(readFileSync(file, "utf8"))) } : { ok: false, json: () => Promise.resolve({}) });
  };
  const errors = [];
  w.addEventListener("error", (e) => errors.push(e.message));
  w.eval(ui);
  const api = (path) => (path in data ? Promise.resolve(JSON.parse(JSON.stringify(data[path]))) : Promise.resolve({}));
  const root = w.document.getElementById("root");
  const mounted = w.ClearrUI.mount(root, { host, api });
  const pages = {};
  for (const page of ["shows", "movies", "history"]) {
    mounted.show(page);
    await settle(w);
    pages[page] = { bad: injected(root), text: root.textContent };
  }
  w.close();
  return { pages, errors };
}

let failures = 0;
const check = (ok, what) => { console.log((ok ? "PASS " : "FAIL ") + "[ui-properties] " + what); if (!ok) failures++; };

for (const host of ["app", "plugin"]) {
  try {
    await fc.assert(
      fc.asyncProperty(fc.record({ show: nasty, season: nasty, movie: nasty, person: nasty, tag: nasty, error: nasty }), async (s) => {
        const { pages, errors } = await render(world(s), host);
        if (errors.length) throw new Error("script error: " + errors[0]);
        for (const [page, p] of Object.entries(pages)) {
          if (p.bad) throw new Error(`${page}: a string became markup: ${p.bad}`);
        }
        // Names are shown exactly as written (nothing eaten or double-escaped).
        const must = [["shows", s.show], ["shows", s.season], ["shows", s.person], ["movies", s.movie], ["history", s.show]];
        for (const [page, value] of must) {
          if (!pages[page].text.includes(value)) throw new Error(`${page}: ${JSON.stringify(value)} isn't shown as written`);
        }
      }),
      { numRuns: RUNS },
    );
    check(true, `${host}: ${RUNS} random libraries full of HTML render safely, every name shown exactly as written`);
  } catch (e) {
    check(false, `${host}: ${e.message.split("\n").slice(0, 6).join(" | ")}`);
  }
}

if (failures) {
  console.log(`${failures} FAILED`);
  process.exit(1);
}
console.log("ALL PASSED");
