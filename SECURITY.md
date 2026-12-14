# Security policy

Clearr deletes files, so security problems are taken seriously.

## Reporting a problem

Please **don't open a public issue** for a security vulnerability. Report it privately through GitHub instead:
**[Report a vulnerability](https://github.com/samuelcomplex/clearr/security/advisories/new)**
(or the repository's **Security** tab → **Report a vulnerability**).

## What happens next

| When | What |
|---|---|
| Within **7 days** | You get a reply confirming the report, and whether it's accepted as a vulnerability. |
| Within **30 days** | A fixed release for an accepted vulnerability (sooner for anything that could delete files or expose API keys). If a fix needs longer, you'll hear why and when. |
| After the fix is released | Coordinated disclosure: a GitHub security advisory describes the problem, the affected versions and the fix, and credits you unless you'd rather not be named. A CVE is requested where it applies. |

Please give the fix a chance to ship before disclosing the vulnerability publicly; if 90 days pass without a fix, you're free to publish.

Useful to include: the Clearr version (shown in the sidebar), how Clearr is reached (LAN only, reverse proxy, VPN),
and steps to reproduce.

## Supported versions

Only the latest release gets security fixes. Clearr updates through Docker (`:latest`) or Jellyfin's plugin catalog,
so staying current is a pull or an update click away.

## How Clearr protects itself

- **No password set:** only devices on your local network (private addresses, Tailscale, VPN) can use the API.
  Set a password before exposing Clearr through a reverse proxy.
- **Password:** stored as a salted PBKDF2 hash. Five wrong attempts from one address lock it out for 10 minutes.
  Changing the password signs out every existing session.
- **Cross-site requests:** anything that changes settings or deletes files must come from Clearr's own page
  (or carry the API key), so another website can't trigger a cleanup through your browser.
- **Secrets on disk:** `settings.json`, `api.key`, `session.key` and the self-signed certificate are readable by Clearr's user only.
- **Deleting:** nothing is deleted unless the mode is **Delete**, checked again before every single item.
  See the README for the rest of the safety rules.
