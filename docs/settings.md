# Settings reference

Everything is set in the web UI (**Settings**). This page explains each setting and its default.

Like Sonarr and Radarr, Settings is split into pages (in the app they're listed under Settings in the sidebar):

| Page | What's on it |
|---|---|
| **Connections** | Jellyfin (app), Sonarr, Radarr, Seerr; removing through Jellyfin (plugin) |
| **Cleanup** | Modes and run times, the show rules, the Daily show tag, per-run limit, grace period, free-space target |
| **Keeping** | Keep tags, favourites, the Leaving soon collection, root folders and Let go |
| **Viewers** | Dropped-off viewers, ignored users, waiting for Seerr requesters |
| **Notifications** | ntfy, Discord, webhook, Home Assistant summary |
| **General** (app) | Language, Debug logging, password and API key, HTTPS |
| **Backup** | Stored backups, Backup now, backup files |

**Reset to defaults** at the top of each page (except Backup) fills that page's settings in with Clearr's defaults after asking. Nothing changes until you click **Save**, and saving makes a backup of your current settings first.

## Connections

| Setting | Notes |
|---|---|
| **Jellyfin** URL and API key | App only (the plugin is inside Jellyfin already). Create the key in *Jellyfin Dashboard → API Keys → +*. |
| **Sonarr** URL and API key | For shows. The key is in *Sonarr → Settings → General*. |
| **Radarr** URL and API key | For movies. The key is in *Radarr → Settings → General*. |
| **Wait for whoever requested it in Seerr** | Off. With Seerr connected, Clearr shows who requested each show, season and movie (and whether they've finished it). With this on, nothing is removed until every requester has finished what they asked for (the requested seasons, or the whole show), even if everyone else is done; a requester who hasn't started counts as not finished. Seerr users are matched to Jellyfin users by their Jellyfin account, or by name; requesters Clearr can't match, and ignored users, never hold anything back. Daily shows aren't affected. |
| **Seerr** URL and API key | Optional, for Jellyseerr or Overseerr. When Clearr removes a whole show or a movie, it's removed in Seerr too, so it shows as not available and can be requested again. Removing single seasons leaves Seerr alone. The key is in *Seerr → Settings → General → API Key*. A Seerr problem is noted in History and never undoes a removal. |
| **Also remove items Sonarr/Radarr don't manage, through Jellyfin** | Plugin only. **Off** by default. When on, finished items that Sonarr/Radarr don't know about are deleted from disk by Jellyfin itself. Nothing is unmonitored anywhere, so if another tool manages them they may come back. |

URLs can be written with or without `http://` and with or without a trailing slash. **Test** checks the values in the form before you save.

## Cleanup

Shows and movies are cleaned up separately: each has its own **mode** and, in the app, its own **daily run time**. So you can, for example, let finished shows go every night while movies stay in Dry run, or run movies only once you trust the results.

### Shows

| Setting | Default | |
|---|---|---|
| **Cleanup mode** | Dry run | **Off**: only track and flag. **Dry run**: the daily run records what it *would* remove. **Delete**: remove files. Applies to the shows' daily run and to *Delete eligible now* on the Shows page. |
| **Daily run at** | 04:00 | App only, in the container's `TZ`. |
| **Remove finished seasons** | On | |
| **Remove whole shows when finished** | On | Unmonitors every existing season, deletes all files, and leaves the show itself monitored so new seasons still arrive. |
| **Only remove whole shows that have Ended** | On | Shows that are still running only lose finished seasons. |
| **Never remove the newest season of a continuing show** | On | Protects a season that's still airing. |
| **Count specials (season 0)** | Off | When off, specials are ignored when deciding whether a show is finished. |

### Movies

| Setting | Default | |
|---|---|---|
| **Cleanup mode** | Dry run | Off, Dry run or Delete, as for shows. Applies to the movies' daily run and to *Delete eligible now* on the Movies page. |
| **Daily run at** | 04:30 | App only, in the container's `TZ`. |

Nothing is ever removed unless that kind's mode is **Delete**, and the mode is checked again before every single item.

**In the plugin**, the daily runs are two Jellyfin scheduled tasks, **Clear finished shows** and **Clear finished movies** (*Dashboard → Scheduled Tasks → Clearr*). Each has its own schedule there: daily, weekly, every few hours, or none at all.

If a scheduled run can't reach Jellyfin, Sonarr, Radarr or Seerr (because one of them is restarting, say), it tries again 30 minutes later, up to 3 times, before waiting for its next scheduled time. A wrong API key or another error that won't fix itself isn't retried.

### Shows and movies

| Setting | Default | |
|---|---|---|
| **Max GB removed per run** | 50 | The most a scheduled run removes; anything over the limit waits for the next run. 0 = no limit. Something bigger than the limit on its own is never removed automatically: it shows in Leaving soon as "Needs your OK", and **Delete eligible now** removes it once you confirm the list. Only what a run actually removes counts towards it. |
| **Only clean up below this much free space** | 0 (off) | When set, Clearr only removes from a drive with less free space than this many GB, starting with what was finished longest ago, and stops as soon as the drive is back above it. Drives with enough space are left alone. Free space comes from Sonarr's and Radarr's *System → Status → Disk Space*; an item whose drive isn't listed there is kept (this includes items the plugin removes through Jellyfin). The per-run limit still applies. |
| **Grace period** | 7 days | Time between the last viewer finishing and the removal. |
| **Refresh the Jellyfin library after a cleanup** | On | So removed items disappear from Jellyfin straight away. |
| **Daily show tag** | empty (off) | A Sonarr tag, such as `daily`, for shows that never finish (news, talk shows). Those are never removed whole or by season; instead each episode is removed once everyone who started it has watched it and its grace period is over. Only that episode is unmonitored, so new episodes keep coming. A file holding several episodes waits until all of them are watched. |
| **Keep tags** | `keep` | Items with any of these tags in Jellyfin, Sonarr or Radarr are never removed. Separate several with commas, such as `keep, 4k`; spaces and case don't matter. While typing, the tags that exist in Sonarr and Radarr are suggested (the Daily show tag field does the same). The Keep buttons add and remove the first one in Sonarr/Radarr; an item kept by another tag shows which, and that tag is removed in Sonarr/Radarr. |
| **Root folders** | none | Tick a Sonarr or Radarr root folder (such as `/kids` or `/anime`) to keep everything in it, instead of marking each item Keep. The list is read from Sonarr and Radarr. Only items Sonarr/Radarr manage have a root folder. Items kept this way (or by a favourite or another tag) can still get their own Keep, which stays if you untick the folder. The opposite, **Let go** on a show or movie in a kept folder, makes an exception for just that one: after a confirmation it's handled like anything outside the folder and will be removed when it's finished. **Undo let go** puts it back. The confirmation can be skipped until you close the page, or switched off for good (**Ask before letting something go from a kept root folder** turns it back on). |
| **Create a Leaving soon collection in Jellyfin** | Off | Keeps a Jellyfin collection (named *Leaving soon* unless you change it) with the shows, seasons and movies that will be removed once their grace period ends, so everyone can find them in Jellyfin's Collections and finish them or mark them Keep. The Shows and Movies pages in Clearr list the same items at the top. Updated after every scheduled run, for shows and movies in Delete mode; items leave it when they're removed, kept or someone starts watching again. Turning the option off leaves the collection as it is; delete it in Jellyfin if you don't want it. Give it a Grace period of a few days so there's time to notice. If your Jellyfin version doesn't put seasons in collections, Clearr lists the show instead. With a free-space target set, only items on a drive that's below the target are listed, since the rest won't go until space runs low. |
| **Keep favourites** | On | A show, season or movie that a tracked user has marked as a favourite in Jellyfin is kept, like a Keep. Favourites of users excluded under **Users** don't count. Unmark it in Jellyfin to let it go. |

## Flags

| Setting | Default | |
|---|---|---|
| **Flag a viewer after this many days without progress** | 30 | A viewer who is *In progress* with no activity for this long has **dropped off**. |
| **"Sampled" means watched at most this many episodes** | 3 | Dropped off after this many episodes or fewer: **Sampled**. More: **Stalled**. **Mid-episode** is added if they stopped partway through an episode. |
| **Dropped-off viewers still hold back cleanup** | On | When on, someone who dropped off still counts as "not finished". Turn off to let cleanup go ahead without them, as long as at least one person finished. |

## Users

Pick accounts that shouldn't count, such as a shared living-room account or a guest, under **Ignore a user**, then **Save**. Ignored users are listed with a **Stop ignoring** button. Ignored users never hold anything back, and their watching doesn't make anything eligible either.

## General

| Setting | Default | |
|---|---|---|
| **Language** | Automatic | App only. The language of Clearr's pages: **English** or **Svenska**. *Automatic* follows your browser, falling back to English. The plugin has no setting: it follows each Jellyfin user's own display language (*Settings → Display → Display language*), and uses English for languages Clearr doesn't have yet. Messages passed on from Sonarr, Radarr or Jellyfin (such as a connection error) stay in their own language. |
| **Debug logging** | Off | App only. Writes every decision to the log files. Turn it on while tracking down a problem. |

## Notifications

Clearr sends a message after a run that removed something, had a failed removal, or stopped with an error. Fill in any of the targets; each one that's set gets the message. **Send test message** checks them without saving.

| Setting | |
|---|---|
| **ntfy topic URL** | The full topic URL, such as `https://ntfy.sh/my-clearr` or your own ntfy server. Pick a topic name nobody would guess. |
| **ntfy access token** | Optional, for protected topics: an access token (`tk_…`) or `user:password`. |
| **Discord webhook URL** | From a channel's *Edit channel → Integrations → Webhooks → New webhook → Copy webhook URL*. |
| **Webhook URL** | Anything else (Home Assistant, n8n, a script). Gets a JSON POST with `title`, `text`, `deleted`, `failed`, `bytesFreed`, `error` and an `items` list. |
| **Language of the messages** | *Automatic* uses Clearr's Language setting in the app and the server's display language (*Dashboard → General*) in the plugin. Pick English or Svenska to override it. |
| **Also after scheduled dry runs that found something** | Off by default. Handy while you're still in Dry run and want to see what would go. |

A target that can't be reached is logged and never stops a run.

### Home Assistant sensor

`/api/summary` (app) or `/Clearr/summary` (plugin) returns a small JSON object: `removedLast30Days`, `freedLast30DaysGb`, `removedTotal`, `freedTotalGb`, `lastRemoved`, `lastRemovedAt`, `failedLast30Days`, `showsMode`, `moviesMode`, `lastRun`, `lastRunAt`, and in the app `nextShowsRun` and `nextMoviesRun`. In `configuration.yaml`:

```yaml
rest:
  - resource: http://clearr:8585/api/summary
    headers:
      X-Api-Key: !secret clearr_api_key   # Settings → Security → API key
    scan_interval: 900
    sensor:
      - name: Clearr freed last 30 days
        value_template: "{{ value_json.freedLast30DaysGb }}"
        unit_of_measurement: GB
      - name: Clearr removed last 30 days
        value_template: "{{ value_json.removedLast30Days }}"
      - name: Clearr last removed
        value_template: "{{ value_json.lastRemoved }}"
```

For the plugin, use `http://jellyfin:8096/Clearr/summary` with the header `Authorization: MediaBrowser Token="…"` and an API key from *Dashboard → API Keys*.

## Backup

Clearr keeps backups of your settings and Keep list on the server (in `/config/backups` in the app, Jellyfin's data folder in the plugin), like Sonarr's *System → Backup*:

- **Weekly**, automatically (in the plugin, checked whenever one of its scheduled tasks runs).
- **Before a restore** and **before a reset to defaults**, automatically.
- **Backup now**, whenever you like.

The newest 10 of each kind are kept. Each one can be restored, downloaded or deleted from the Backup page; restoring asks first and makes a backup of what you have now. Like the backup files below, they contain your API keys but not the UI password.

**Download backup** saves your settings and the Keep list as one JSON file; **Restore from file…** loads one, in the app or the plugin, from this or an older version of Clearr. The file contains your Sonarr, Radarr and Jellyfin API keys, so keep it somewhere safe. The UI password isn't in it, and restoring keeps the password, the *Also remove items Sonarr/Radarr don't manage* choice and (in the plugin) the Jellyfin connection of the server you restore on.

## Security (app)

| Setting | |
|---|---|
| **Password** | Optional. Until one is set, Clearr only answers devices on your local network (private addresses, Tailscale and similar VPNs). Set one before exposing Clearr through a reverse proxy. Changing it signs everyone out. Five wrong attempts lock that address out for 10 minutes. |
| **API key** | For scripts and dashboards: send it as an `X-Api-Key` header. It works with or without a password. |

## HTTPS (app)

Not needed if a reverse proxy already serves Clearr over HTTPS.

| Setting | Default | |
|---|---|---|
| **Enable HTTPS** | Off | |
| **HTTPS port** | 8586 | Inside the container. Map it in Docker too (`8586:8586`). |
| **Certificate file** | empty | Empty means a self-signed certificate that Clearr creates and keeps in `/config`. Otherwise a `.pfx`/`.p12`, or a PEM certificate such as Let's Encrypt's `fullchain.pem`. Mount the folder read-only, for example `/path/to/certs:/certs:ro`. |
| **Private key file** | empty | For PEM certificates, such as `privkey.pem`. |
| **Certificate password** | empty | For password-protected `.pfx` files or encrypted keys. |

**Check certificate** tests the files before you save. HTTPS changes take effect after **Restart Clearr**, which needs `restart: unless-stopped`. If the certificate can't be loaded at startup, Clearr keeps running on HTTP and shows the error in Settings.
