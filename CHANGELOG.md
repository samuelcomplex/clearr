# Changelog

All notable changes to Clearr. Versions follow [semantic versioning](https://semver.org): until 1.0, a minor version (0.**x**.0) can change behaviour, and the notes say how.

The Jellyfin plugin ([Clearr for Jellyfin](https://github.com/samuelcomplex/clearr-plugin)) is built from the same core. Its version `2.<minor>.<patch>.<build>` follows Clearr's.

## [Unreleased]

## [0.2.0] – 2026-12-14

The first public release.

### Clearing
- Tracks each Jellyfin user's progress for every show, season and movie, and clears what everyone who started has finished, through Sonarr and Radarr.
- Flags viewers who dropped off: Sampled, Stalled, Mid-episode.
- Keep per show, season or movie, mirrored as a `keep` tag in Sonarr/Radarr; tags set in Jellyfin, Sonarr or Radarr are respected too.
- Whole shows are removed with their seasons unmonitored and the show left monitored, so new seasons still arrive.

### Safety
- Nothing is removed unless the mode is Delete, enforced by the server and **checked again before every item**: switching away from Delete during a run stops it.
- Preview with sizes, a strict per-run size limit (something bigger than the limit on its own is never removed automatically; it waits in Leaving soon for your OK through "Delete eligible now"), unmonitor-before-delete, and a guard against files Jellyfin hasn't seen yet.
- Tested against hundreds of randomly generated libraries, compared with an independent re-implementation of the rules.

### Security
- Without a password, only devices on the local network can use Clearr, also behind a reverse proxy.
- Protection against other websites triggering actions through your browser.
- Five wrong passwords lock that address out for 10 minutes; changing the password signs everyone out.
- API keys and secrets on disk are readable by Clearr's user only; security headers on every page.

### Shows and movies, languages
- Shows and movies each have their own cleanup mode and daily run time (two scheduled tasks in the plugin), so you can clean up one without the other.
- A scheduled run that can't reach a server (one is restarting, say) is tried again every 30 minutes, up to 3 times.
- English and Swedish, following the browser or a setting (the plugin follows each Jellyfin user's display language). Reasons, History and results are translated too; older History entries keep their English text.

### Running
- Docker image for amd64 and arm64 on Alpine, running as `PUID`/`PGID` (or Docker's `user:`), with a health check.
- HTTPS on port 8586 with your own certificate or a self-signed one.
- Log files in `/config/logs` with rotation, a Logs page and a Debug logging option that records every call to Jellyfin, Sonarr, Radarr and Seerr (answer and time taken, never API keys), what each run decided for every show, season and movie and why, and when the next runs are due.
- Settings carry a format version and are upgraded automatically, with a backup; a damaged settings file no longer stops Clearr from starting.
- Much faster on large libraries: Jellyfin and Sonarr requests run side by side.
- Backup and restore of settings and the Keep list as one file.
- FAQ: how to use Sonarr's and Radarr's Recycling Bin as an undo for removals.

### Seerr
- Shows who requested each show, season and movie, in the library, History, notifications and Statistics; optionally waits until the requester has finished it.
- Optional Jellyseerr/Overseerr connection: removed shows and movies are removed there too, so they can be requested again.

### Settings
- Split into pages like Sonarr/Radarr: Connections, Cleanup, Keeping, Viewers, Notifications, General (app) and Backup, listed under Settings in the app's sidebar. Each page has **Reset to defaults** (asks first; saving makes a backup first).
- Stored backups: weekly and before every restore or reset, plus **Backup now**; restore, download or delete them from the Backup page.

### Help
- ⓘ icons explain the settings that tend to surprise (modes, the show rules, grace period, limits, free-space target, tags, favourites, dropped-off viewers, ignored users, Seerr requesters, Leaving soon) on hover or tap; long help texts moved into them. Viewer flags explain themselves on hover.

### Problems
- Problems from background runs show at the top of every page (stopped runs, unreachable services, failed removals or notifications, collection and free-space errors) until dismissed.

### Statistics
- The History page starts with statistics: space freed and items removed per month for the last year, and the shows and movies viewers drop most often.

### Notifications
- A message after each run that removed something or ran into trouble, to ntfy, Discord and/or any JSON webhook, with a test button. Optional messages after dry runs.
- `/api/summary` for a Home Assistant REST sensor: removals and space freed in the last 30 days, totals, modes and next runs.

### Keeping
- Ignored users are picked from a drop-down and listed with a remove button, so long user lists stay manageable.
- Several Keep tags, separated by commas (`keep, 4k`), with suggestions from Sonarr's and Radarr's tags while typing.
- Optional **Leaving soon** collection in Jellyfin with everything that will go once its grace period ends.
- Favourites in Jellyfin are kept automatically (Keep favourites, on by default).
- Daily shows: with a Sonarr tag of your choice, news and talk shows lose each episode once everyone who started it has seen it.
- Optional free-space target: only clean up drives that are running low, longest-finished first, stopping once there's enough room.
- Whole Sonarr/Radarr root folders (a Kids or Anime folder, say) can be kept from Settings. Anything kept that way, by a favourite or by another tag can still get a Keep of its own; a single show or movie can be let go from a kept folder (with a confirmation).

[Unreleased]: https://github.com/samuelcomplex/clearr/compare/v0.2.0...main
[0.2.0]: https://github.com/samuelcomplex/clearr/releases/tag/v0.2.0
