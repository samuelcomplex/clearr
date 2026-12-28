# Clearr — notes for Claude

Clearr removes watched TV seasons, shows and movies once everyone who started them has finished, through
Sonarr/Radarr (or Jellyfin directly). Two products share `src/Clearr.Core`:
- **Clearr** (this repo): standalone *arr-style Docker app, `src/Clearr`, image `ghcr.io/samuelcomplex/clearr`.
- **Clearr for Jellyfin** (github.com/samuelcomplex/clearr-plugin): Jellyfin plugin; includes this repo as the
  submodule `external/clearr`. Its "Sync with Clearr and release" workflow pulls new Clearr commits every 6 hours,
  tests, and publishes a release by itself. Anything in Clearr.Core must keep working in both hosts (net8 for Core).

## Layout
- `src/Clearr.Core` — engine (`ClearrEngine`), rules (`Analyzer`), settings (`Settings.cs`, `SettingsRules`),
  clients for Jellyfin/Sonarr/Radarr/Seerr, storage (`Storage/Stores.cs`), and the shared UI (`ui/clearr-ui.js`,
  `clearr-ui.css`, `lang-en.json`, `lang-sv.json`).
- `src/Clearr` — the app host: API endpoints (`Program.cs`), scheduler, auth, `wwwroot` shell.
- `tests/Clearr.Tests` — the main test harness (console app, fake servers in `FakeServers.cs`),
  `SafetyTests.cs` = deletion safety scenarios + 300 randomized worlds checked against an independent oracle.
- `tests/Integration` — end-to-end against real containers. `tests/ui` — jsdom smoke test.
  `tests/browser` — Playwright + axe against `tools/Demo`. `tests/Clearr.Mutation` — Stryker wrapper.

## Testing — run before every push
```sh
dotnet run --project tests/Clearr.Tests            # everything (~30 s); "... Clearr.Tests safety" = safety only
npx eslint --max-warnings 0 && npm run test:ui      # UI lint + smoke
npm run test:browser                                # real Chromium, desktop + phone, accessibility
tools/compat-local.sh                               # real Jellyfin/Sonarr/Radarr/Seerr in Docker (~5 min)
for p in src/Clearr tests/Clearr.Tests tests/Integration tools/Demo; do dotnet format "$p" --verify-no-changes; done
for p in src/Clearr tests/Clearr.Tests tests/Integration tools/Demo; do dotnet build "$p" -p:ContinuousIntegrationBuild=true; done   # warnings = errors
```
Run `tools/compat-local.sh` whenever a change touches a client, the engine's calls to Jellyfin/*arr/Seerr, or
collections — real servers have behaved differently from the fakes many times (eventual consistency in Jellyfin
collections, Sonarr's episode list lagging after a rescan, Seerr setup endpoints).

## Rules
- **Never say tests pass until every workflow in BOTH repos has finished green on the pushed commit**, including
  each Compatibility check job (`gh api repos/samuelcomplex/<repo>/actions/runs`). The plugin's Lint runs a Release
  build with real Jellyfin packages and analyzers (e.g. CA1822), which the app build doesn't.
- Deletion safety comes first. Every new rule that keeps or deletes something gets a safety test AND is
  mutation-checked: break the rule by hand, confirm a test fails, restore. Extend the oracle in SafetyTests for
  new rules. Keep separate RNG streams there so existing random choices don't shift.
- `lang-en.json` and `lang-sv.json` must have the same keys and placeholders (the UI smoke test checks).
  Titles stay in English in both.
- Settings changes need a migration in `SettingsMigrations` if the shape changes, and a reset-to-default entry.
- Commit messages: plain, no `Co-Authored-By` or `Claude-Session` trailer lines. `main` only takes pull requests: push a branch, open a PR, and merge it once its checks pass.
- The owner's server (Clearr at http://192.168.1.6:8585, deployed as Portainer stack 5) is updated only when
  the owner asks. Never type passwords into anything; the owner signs in themselves.
- Clearr's PUID must differ from Sonarr/Radarr's (1001) in the owner's setup.
- Tell the owner in advance when a command will behave unusually (long-running steps, reboots).
- The owner prefers GUI instructions over command-line ones when they need to do something themselves.
