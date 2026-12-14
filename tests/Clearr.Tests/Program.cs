// Clearr end-to-end tests against in-process fake Jellyfin/Sonarr/Radarr servers.
// Run: dotnet run --project tests/Clearr.Tests
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Clearr.Core;
using Clearr.Storage;
using Clearr.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Clearr.Clients;

// Fake servers answer at once, so the waits for a real Jellyfin's collections only slow the tests down.
JellyfinClient.CollectionWaitScale = 0.01;

// "safety" runs only the deletion safety tests (used by mutation testing).
if (args.Contains("safety"))
{
    return await SafetyTests.RunAsync() == 0 ? 0 : 1;
}

var fails = 0;
void Expect(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
    {
        fails++;
    }
}

const long GB = 1024L * 1024 * 1024;
var now = DateTime.UtcNow;
var w = new FakeWorld();
string Id() => Guid.NewGuid().ToString("N");

w.Users.AddRange(new[] { ("u-anna", "Anna"), ("u-bjorn", "Bjorn"), ("u-cleo", "Cleo") });
var fileId = 1;

FakeWorld.Show AddShow(string name, string status, int tvdb, int[] eps, int? sonarrId, long sizePerFile, int extraFilesInLastSeason = 0, string[]? sonarrTags = null)
{
    var show = new FakeWorld.Show(Id(), name, status, tvdb, new(), new());
    for (var s = 1; s <= eps.Length; s++)
    {
        var seasonId = Id();
        show.Seasons.Add((seasonId, s));
        for (var e = 1; e <= eps[s - 1]; e++)
        {
            w.Episodes.Add(new FakeWorld.Ep(Id(), show.Id, seasonId, s, e));
        }
    }

    w.Shows.Add(show);
    if (sonarrId is int sid)
    {
        var tagIds = (sonarrTags ?? Array.Empty<string>()).Select(t =>
        {
            var existing = w.SonarrTags.FirstOrDefault(x => x.Value == t).Key;
            if (existing == 0)
            {
                existing = w.SonarrTags.Count + 1;
                w.SonarrTags[existing] = t;
            }

            return (JsonNode)existing;
        }).ToArray();
        w.SonarrSeries[sid] = new JsonObject
        {
            ["id"] = sid,
            ["title"] = name,
            ["tvdbId"] = tvdb,
            ["monitored"] = true,
            ["tags"] = new JsonArray(tagIds),
            ["seasons"] = new JsonArray(Enumerable.Range(0, eps.Length + 1).Select(n => (JsonNode)new JsonObject { ["seasonNumber"] = n, ["monitored"] = n > 0 }).ToArray()),
        };
        for (var s = 1; s <= eps.Length; s++)
        {
            var count = eps[s - 1] + (s == eps.Length ? extraFilesInLastSeason : 0);
            for (var e = 0; e < count; e++)
            {
                w.EpisodeFiles.Add((fileId++, sid, s, sizePerFile));
            }
        }
    }

    return show;
}

void Watch(string user, IEnumerable<FakeWorld.Ep> eps, DateTime when) { foreach (var e in eps) { w.UserData[(user, e.Id)] = (true, 0, when); } }
List<FakeWorld.Ep> Eps(FakeWorld.Show s, int? season = null) => w.Episodes.Where(e => e.SeriesId == s.Id && (season == null || e.Season == season)).ToList();

var done = AddShow("Done Show", "Ended", 100, new[] { 2, 2 }, 1, 5 * GB);
Watch("u-anna", Eps(done), now.AddDays(-40));
Watch("u-bjorn", Eps(done), now.AddDays(-35));

var running = AddShow("Running Show", "Continuing", 200, new[] { 3, 2 }, 2, 2 * GB);
Watch("u-anna", Eps(running), now.AddDays(-30));

var ended = AddShow("Ended Show", "Ended", 300, new[] { 2, 2 }, 3, 1 * GB);
Watch("u-anna", Eps(ended), now.AddDays(-20));
Watch("u-bjorn", Eps(ended, 1), now.AddDays(-10));
w.UserData[("u-bjorn", Eps(ended, 2)[0].Id)] = (false, 9_000_000_000, now.AddDays(-1));
w.UserData[("u-cleo", Eps(ended, 1)[0].Id)] = (true, 0, now.AddDays(-60));

var unmanaged = AddShow("Unmanaged Show", "Ended", 400, new[] { 2 }, null, 0);
Watch("u-anna", Eps(unmanaged), now.AddDays(-40));

var newEp = AddShow("New Episode Show", "Ended", 500, new[] { 2 }, 5, 1 * GB, extraFilesInLastSeason: 1);
Watch("u-anna", Eps(newEp), now.AddDays(-40));

var sonarrKept = AddShow("Sonarr Kept Show", "Ended", 600, new[] { 1 }, 6, 1 * GB, sonarrTags: new[] { "keep" });
Watch("u-anna", Eps(sonarrKept), now.AddDays(-40));

void AddMovie(string name, int tmdb, int? radarrId, long size, string[]? tags = null)
{
    var m = new FakeWorld.Movie(Id(), name, 2020, tmdb, (tags ?? Array.Empty<string>()).ToList());
    w.Movies.Add(m);
    if (radarrId is int rid)
    {
        w.RadarrMovies[rid] = new JsonObject
        {
            ["id"] = rid,
            ["title"] = name,
            ["tmdbId"] = tmdb,
            ["monitored"] = true,
            ["hasFile"] = true,
            ["tags"] = new JsonArray(),
            ["movieFile"] = new JsonObject { ["id"] = 1000 + rid, ["size"] = size },
        };
    }
}

AddMovie("Finished Movie", 10, 1, 8 * GB);
AddMovie("Half Movie", 20, 2, 4 * GB);
AddMovie("Not In Radarr", 30, null, 0);
AddMovie("Jellyfin Kept Movie", 40, 4, 3 * GB, new[] { "Keep" });
w.UserData[("u-anna", w.Movies[0].Id)] = (true, 0, now.AddDays(-20));
w.UserData[("u-bjorn", w.Movies[1].Id)] = (false, 30_000_000_000, now.AddDays(-50));
w.UserData[("u-anna", w.Movies[3].Id)] = (true, 0, now.AddDays(-20));

var (fake, url) = await FakeServers.StartAsync(w);
var tmp = Path.Combine(Path.GetTempPath(), "clearr-test-" + Guid.NewGuid().ToString("N")[..8]);
var paths = new ConfigPaths(tmp);
var settings = new SettingsStore(paths);
var keep = new KeepStore(paths);
var history = new HistoryStore(paths);
settings.Save(new ClearrSettings
{
    Jellyfin = new() { Url = url + "/jf", ApiKey = "jf-key" },
    Sonarr = new() { Url = url + "/sonarr", ApiKey = "sonarr-key" },
    Radarr = new() { Url = url + "/radarr", ApiKey = "radarr-key" },
    ShowsMode = CleanupMode.DryRun,
    MoviesMode = CleanupMode.DryRun,
});

var factory = new SimpleFactory();
var source = new JellyfinApiSource(factory, settings.Get);
var svc = new ClearrEngine(factory, settings.Get, source, keep, history, NullLogger.Instance);

// ---------------------------------------------------------------- report
var (_, report, _, _) = await svc.BuildAsync(default);
Console.WriteLine("  shows: " + string.Join(", ", report.Shows.Select(x => x.Name)) + " | movies: " + string.Join(", ", report.Movies.Select(x => x.Name)));
ShowReport S(string n) => report.Shows.Single(x => x.Name == n);
MovieReport M(string n) => report.Movies.Single(x => x.Name == n);

Expect(report.SonarrConnected && report.RadarrConnected && report.Warnings.Count == 0, "Connected to fake Sonarr and Radarr");
Expect(S("Done Show").Eligible && S("Done Show").Managed, "Done Show: whole show eligible");
Expect(S("Running Show").Seasons[0].Eligible && !S("Running Show").Seasons[1].Eligible && S("Running Show").Seasons[1].Reason.Contains("continuing"), "Running Show: S1 eligible, newest season protected");
Expect(!S("Running Show").Eligible && S("Running Show").Reason.Contains("Continuing"), "Running Show: whole-show blocked (Continuing)");
var cleo = S("Ended Show").Users.Single(u => u.UserName == "Cleo");
Expect(cleo.Flags.Contains("Sampled") && !S("Ended Show").Seasons[0].Eligible, "Ended Show: Cleo flagged Sampled, blocks S1");
var bjorn = S("Ended Show").Users.Single(u => u.UserName == "Bjorn");
Expect(bjorn.Status == "InProgress" && bjorn.Flags.Count == 0 && bjorn.LastEpisode == "S02E01", "Ended Show: Bjorn actively watching, last S02E01");
Expect(!S("Unmanaged Show").Eligible && !S("Unmanaged Show").Managed && S("Unmanaged Show").Reason.Contains("Not in Sonarr"), "Unmanaged Show: not eligible (not in Sonarr)");
Expect(S("Sonarr Kept Show").Kept && S("Sonarr Kept Show").KeptBy == "Sonarr tag" && !S("Sonarr Kept Show").Eligible, "Sonarr keep tag respected");
Expect(M("Finished Movie").Eligible, "Finished Movie eligible");
var half = M("Half Movie").Users.Single(u => u.UserName == "Bjorn");
Expect(!M("Half Movie").Eligible && half.Flags.Contains("Sampled") && half.Flags.Contains("MidEpisode"), "Half Movie: Bjorn stopped mid-movie, flagged, blocks");
Expect(!M("Not In Radarr").Managed && !M("Not In Radarr").Eligible == true || !M("Not In Radarr").Managed, "Not In Radarr: unmanaged");
Expect(M("Jellyfin Kept Movie").Kept && M("Jellyfin Kept Movie").KeptBy == "Jellyfin tag", "Jellyfin keep tag respected (case-insensitive)");

// ---------------------------------------------------------------- dry run + guard
var filesBefore = w.EpisodeFiles.Count;
var dry = await svc.CleanupAsync(true, false, default);
string Line(HistoryEntry a) => $"{a.Action} {a.Kind} {a.Title} {a.SeasonName} {a.Bytes / GB}GB :: {a.Detail}";
Console.WriteLine("  dry run:\n    " + string.Join("\n    ", dry.Actions.Select(Line)));
Expect(dry.Actions.Any(a => a.Action == "WouldDelete" && a.Title == "Done Show" && a.Kind == "Show" && a.Bytes == 20 * GB), "Dry run: Done Show would go (20 GB from Sonarr sizes)");
Expect(dry.Actions.Any(a => a.Action == "WouldDelete" && a.Title == "Running Show" && a.SeasonName == "Season 1" && a.Bytes == 6 * GB), "Dry run: Running Show S1 would go (6 GB)");
Expect(dry.Actions.Any(a => a.Action == "WouldDelete" && a.Kind == "Movie" && a.Title.StartsWith("Finished Movie") && a.Bytes == 8 * GB), "Dry run: Finished Movie would go (8 GB)");
Expect(dry.Actions.Any(a => a.Action == "Skipped" && a.Title == "New Episode Show" && a.Detail.Contains("waiting for Jellyfin")), "Safety: show with a file Jellyfin hasn't seen is skipped");
Expect(w.EpisodeFiles.Count == filesBefore && w.Log.Count == 0 && history.GetAll().Count == 0, "Dry run changed nothing and wasn't recorded");

var refused = await svc.CleanupAsync(false, true, default);
Expect(refused.ErrorMsg?.Code == "error.refusedBoth" && refused.Error!.Contains("Dry run") && w.Log.Count == 0, "Real cleanup refused while mode is DryRun");

// ---------------------------------------------------------------- keep
var msg = await svc.SetKeepAsync(running.Id, "show", true, default);
Expect(msg.Contains("Sonarr") && w.SonarrSeries[2]["tags"]!.AsArray().Any(t => w.SonarrTags[t!.GetValue<int>()] == "keep"), "Keep show: stored and tagged 'keep' in Sonarr");
(_, report, _, _) = await svc.BuildAsync(default);
Expect(S("Running Show").Kept && !S("Running Show").Seasons[0].Eligible, "Kept show: its seasons are no longer eligible");
await svc.SetKeepAsync(running.Id, "show", false, default);
Expect(w.SonarrSeries[2]["tags"]!.AsArray().Count == 0, "Un-keep show: Sonarr tag removed");
await svc.SetKeepAsync(done.Seasons[1].Id, "season", true, default);
(_, report, _, _) = await svc.BuildAsync(default);
Expect(!S("Done Show").Eligible && S("Done Show").Seasons[0].Eligible && !S("Done Show").Seasons[1].Eligible, "Kept season: blocks whole-show removal, other season still eligible");
await svc.SetKeepAsync(done.Seasons[1].Id, "season", false, default);

// ---------------------------------------------------------------- delete with per-run limit
var st = settings.Get();
st.SetModes(CleanupMode.Delete);
st.MaxDeleteGbPerRun = 12;
settings.Save(st);
var run1 = await svc.CleanupAsync(false, true, default);
Console.WriteLine("  run 1 (12 GB limit):\n    " + string.Join("\n    ", run1.Actions.Select(Line)));
Expect(run1.Actions.Single(a => a.Title == "Done Show") is { Action: "Skipped" } held && held.Parts.Single().Code == "outcome.overLimit" && w.EpisodeFiles.Any(f => f.SeriesId == 1),
    "Run 1 (scheduled): Done Show (20 GB, over the 12 GB limit on its own) is held for the user's OK, its files untouched");
Expect(run1.Actions.Single(a => a.Title == "Running Show").Action == "Deleted" && run1.Actions.Single(a => a.Title.StartsWith("Finished Movie", StringComparison.Ordinal)) is { Action: "Skipped" } lim && lim.Parts.Single().Code == "outcome.limit",
    "Run 1 (scheduled): what fits is removed (6 GB), the next item waits for a later run");
Expect(run1.Actions.Where(a => a.Action == "Deleted").Sum(a => a.Bytes) <= 12L * 1024 * 1024 * 1024, "Run 1 (scheduled): never more than the limit");
var builtHeld = await svc.BuildAsync(default);
await svc.AddLeavingAsync(builtHeld, default);
Expect(builtHeld.Report.Leaving.SingleOrDefault(x => x.Title == "Done Show")?.Held?.Code == "outcome.overLimit", "Leaving soon: Done Show is marked as needing the user's OK");
var run1b = await svc.CleanupAsync(false, true, default, byHand: true);
Console.WriteLine("  run 1b (by hand, 12 GB limit):\n    " + string.Join("\n    ", run1b.Actions.Select(Line)));
Expect(run1b.Actions.Single(a => a.Title == "Done Show").Action == "Deleted" && !w.EpisodeFiles.Any(f => f.SeriesId == 1), "Run 1b (Delete eligible now): Done Show is removed once the user confirms, all its files deleted in Sonarr");
Expect(run1b.Actions.Single(a => a.Title.StartsWith("Finished Movie", StringComparison.Ordinal)).Action == "Skipped", "Run 1b (Delete eligible now): the rest still respects the limit");
var s1 = w.SonarrSeries[1];
Expect(s1["monitored"]!.GetValue<bool>() && s1["seasons"]!.AsArray().All(x => !x!["monitored"]!.GetValue<bool>()), "Run 1b: Done Show's seasons unmonitored, show itself still monitored");
Expect(w.JellyfinRefreshes >= 1, "Runs 1 and 1b: Jellyfin library refresh requested");
Expect(w.EpisodeFiles.Any(f => f.SeriesId == 5) && w.EpisodeFiles.Any(f => f.SeriesId == 3), "Run 1: New Episode Show and Ended Show untouched");

st = settings.Get();
st.MaxDeleteGbPerRun = 0;
st.Notifications = new NotificationSettings { NtfyUrl = url + "/ntfy/clearr", NtfyToken = "tk_123", DiscordWebhookUrl = url + "/discord", WebhookUrl = url + "/hook-fail" };
settings.Save(st);
var run2 = await svc.CleanupAsync(false, true, default);
Console.WriteLine("  run 2 (no limit):\n    " + string.Join("\n    ", run2.Actions.Select(Line)));
Expect(!w.EpisodeFiles.Any(f => f.SeriesId == 2 && f.Season == 1) && w.EpisodeFiles.Count(f => f.SeriesId == 2 && f.Season == 2) == 2, "Run 2: Running Show S1 files deleted, S2 kept");
var s2 = w.SonarrSeries[2]["seasons"]!.AsArray();
Expect(!s2.Single(x => x!["seasonNumber"]!.GetValue<int>() == 1)!["monitored"]!.GetValue<bool>() && s2.Single(x => x!["seasonNumber"]!.GetValue<int>() == 2)!["monitored"]!.GetValue<bool>(), "Run 2: Running Show S1 unmonitored, S2 still monitored");
Expect(!w.RadarrMovies[1]["monitored"]!.GetValue<bool>() && w.RadarrMovies[1]["movieFile"] == null, "Run 2: Finished Movie unmonitored and file deleted in Radarr");
Expect(w.RadarrMovies[2]["movieFile"] != null && w.RadarrMovies[4]["movieFile"] != null, "Run 2: Half Movie and kept movie untouched");
var log = string.Join(",", w.Log);
Expect(w.Log.IndexOf("PUT movie 1") < w.Log.IndexOf("DELETE moviefile 1001"), "Run 2: unmonitor happens before delete");
Expect(history.GetAll().Count(h => h.Action == "Deleted") == 3, "History: 3 deletions recorded");

// ---------------------------------------------------------------- notifications and summary
var ntfy = w.Notifications.Single(n => n.Path == "/ntfy/clearr");
Expect(ntfy.Headers["Authorization"] == "Bearer tk_123" && ntfy.Headers["Title"].StartsWith("=?UTF-8?B?") && ntfy.Body.Contains("Finished Movie") && !ntfy.Body.Contains("Running Show"), "ntfy: one message after the run, with token, title and the removed item (only what this run removed)");
var discord = JsonNode.Parse(w.Notifications.Single(n => n.Path == "/discord").Body)!;
Expect(discord["content"]!.GetValue<string>().StartsWith("**Clearr removed 1 item") && discord["allowed_mentions"]!["parse"]!.AsArray().Count == 0, "Discord: title and list, no @mentions");
var hook = JsonNode.Parse(w.Notifications.Single(n => n.Path == "/hook-fail").Body)!;
Expect(hook["deleted"]!.GetValue<int>() == 1 && hook["items"]!.AsArray().Count >= 1 && hook["bytesFreed"]!.GetValue<long>() > 0, "Webhook: JSON with counts, sizes and items");
Expect(run2.Error == null && run2.Actions.Count(a => a.Action == "Deleted") == 1, "A failing notification target doesn't affect the run");
var probs = new ProblemStore(new ConfigPaths(Path.Combine(Path.GetTempPath(), "clearr-problems-" + Guid.NewGuid().ToString("N")[..8])));
svc.Problems = probs;
await svc.TestNotificationsAsync(settings.Get().Notifications, default);
Expect(probs.All().Count == 0, "A test message's failure isn't recorded as a problem (the Test button shows it)");
var before = w.Notifications.Count;
await svc.CleanupAsync(false, true, default);
Expect(w.Notifications.Count == before, "Nothing removed: no notification");
var goodSonarr = settings.Get().Sonarr.Url;
var badSonarr = settings.Get();
badSonarr.Sonarr.Url = "http://127.0.0.1:1";
settings.Save(badSonarr);
await svc.CleanupAsync(false, true, default);
await svc.CleanupAsync(false, true, default);
var connProblem = probs.All().SingleOrDefault(p => p.Message.Code == "problem.connection");
Expect(connProblem is { Count: 2 } && connProblem.Message.ToString().Contains("Sonarr"), "A cleanup that can't reach Sonarr shows up as a problem (counted, not repeated)");
await svc.BuildAsync(default);
Expect(probs.All().Single(p => p.Message.Code == "problem.connection").Count == 2, "Just opening a page doesn't add problems");
badSonarr = settings.Get();
badSonarr.Sonarr.Url = goodSonarr;
settings.Save(badSonarr);
st = settings.Get();
st.Language = "sv";
settings.Save(st);
var notifyTest = await svc.TestNotificationsAsync(settings.Get().Notifications, default);
Expect(notifyTest.Single(r => r.Target == "ntfy").Error == null && notifyTest.Single(r => r.Target == "webhook").Error!.Contains("500") && JsonNode.Parse(w.Notifications.Last(n => n.Path == "/discord").Body)!["content"]!.GetValue<string>().Contains("Aviseringar från Clearr"), "Test message reports each target and follows the Language setting");
st.Language = "";
st.Notifications.Language = "sv";
settings.Save(st);
await svc.TestNotificationsAsync(settings.Get().Notifications, default);
Expect(JsonNode.Parse(w.Notifications.Last(n => n.Path == "/discord").Body)!["content"]!.GetValue<string>().Contains("Aviseringar från Clearr"), "The notification language setting wins over Clearr's own language");
st.Notifications = new();
settings.Save(st);
Expect(Messages.Text("notify.more", "de-DE", new() { ["count"] = 2 }) == "…and 2 more" && Messages.Text("notify.more", "sv-SE", new() { ["count"] = 2 }) == "…och 2 till", "Server-side text: Swedish, English for other languages");
var sum = ClearrSummary.Build(history.GetAll(), settings.Get(), DateTime.UtcNow);
Expect(sum["removedTotal"]!.GetValue<int>() == 3 && sum["removedLast30Days"]!.GetValue<int>() == 3 && sum["freedTotalGb"]!.GetValue<double>() > 0 && sum["showsMode"]!.GetValue<string>() == "Delete", "Summary for Home Assistant: removals, space freed, modes");

// ---------------------------------------------------------------- plugin fallback: delete through Jellyfin
var fakeDeleter = new FakeDeleter();
var direct = new ClearrEngine(factory, settings.Get, source, keep, history, NullLogger.Instance, fakeDeleter);
(_, report, _, _) = await direct.BuildAsync(default);
Expect(!S("Unmanaged Show").Eligible && S("Unmanaged Show").Via == null, "Fallback available but off (default): unmanaged show still not removable");
st = settings.Get();
st.AllowDirectDelete = true;
settings.Save(st);
(_, report, _, _) = await direct.BuildAsync(default);
Expect(S("Unmanaged Show").Eligible && S("Unmanaged Show").Via == "Jellyfin" && report.DirectDelete, "Fallback on: unmanaged show eligible via Jellyfin");
Expect(S("Ended Show").Via == "Sonarr", "Managed shows still go through Sonarr");
(_, report, _, _) = await svc.BuildAsync(default);
Expect(!S("Unmanaged Show").Eligible, "App (no deleter) ignores the fallback setting");
var drd = await direct.CleanupAsync(true, false, default);
var dItem = drd.Actions.SingleOrDefault(a => a.Title == "Unmanaged Show");
Expect(dItem?.Action == "WouldDelete" && dItem.Detail.Contains("through Jellyfin") && dItem.Bytes == 123 && fakeDeleter.Deleted.Count == 0, "Fallback dry run: listed with the deleter's size, nothing deleted");
var drr = await direct.CleanupAsync(false, true, default);
Expect(drr.Actions.Single(a => a.Title == "Unmanaged Show").Action == "Deleted" && fakeDeleter.Deleted.SequenceEqual(new[] { "Show:" + unmanaged.Id }), "Fallback delete: whole unmanaged show removed through the deleter");
st = settings.Get();
st.AllowDirectDelete = false;
settings.Save(st);

// ---------------------------------------------------------------- web app: auth + guard over HTTP
var appDir = Path.Combine(tmp, "app");
Environment.SetEnvironmentVariable("CLEARR_CONFIG_DIR", appDir);
Environment.SetEnvironmentVariable("CLEARR_PORT", "16565");
Environment.SetEnvironmentVariable("ASPNETCORE_CONTENTROOT", AppContext.BaseDirectory);
var webroot = AppContext.BaseDirectory;
while (webroot != null && !Directory.Exists(Path.Combine(webroot, "src", "Clearr", "wwwroot"))) { webroot = Path.GetDirectoryName(webroot.TrimEnd('/')); }
Environment.SetEnvironmentVariable("ASPNETCORE_WEBROOT", Path.Combine(webroot!, "src", "Clearr", "wwwroot"));
Environment.SetEnvironmentVariable("Logging__LogLevel__Default", "Warning");
Directory.CreateDirectory(appDir);
new SettingsStore(new ConfigPaths(appDir)).Save(new ClearrSettings { Jellyfin = new() { Url = url + "/jf", ApiKey = "jf-key" }, Sonarr = new() { Url = url + "/sonarr", ApiKey = "sonarr-key" }, Https = new() { Enabled = true, Port = 16566 } });

// ---------------------------------------------------------------- certificates
var certDir = Path.Combine(tmp, "certs");
Directory.CreateDirectory(certDir);
using (var rsa = System.Security.Cryptography.RSA.Create(2048))
{
    var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=clearr.test", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
    using var c = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(90));
    File.WriteAllText(Path.Combine(certDir, "fullchain.pem"), c.ExportCertificatePem());
    File.WriteAllText(Path.Combine(certDir, "privkey.pem"), rsa.ExportPkcs8PrivateKeyPem());
    File.WriteAllBytes(Path.Combine(certDir, "cert.pfx"), c.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "pfx-pass"));
}

var cp = new ConfigPaths(Path.Combine(tmp, "certcfg"));
using (var pem = Clearr.Api.Certificates.Load(new HttpsSettings { CertificatePath = Path.Combine(certDir, "fullchain.pem"), KeyPath = Path.Combine(certDir, "privkey.pem") }, cp))
{
    Expect(pem.HasPrivateKey && Clearr.Api.Certificates.Describe(pem).Contains("clearr.test"), "PEM certificate + key (Let's Encrypt / NPM style) loads");
}

using (var pfx = Clearr.Api.Certificates.Load(new HttpsSettings { CertificatePath = Path.Combine(certDir, "cert.pfx"), CertificatePassword = "pfx-pass" }, cp))
{
    Expect(pfx.HasPrivateKey, "Password-protected .pfx loads");
}

using (var self = Clearr.Api.Certificates.Load(new HttpsSettings(), cp))
{
    Expect(self.HasPrivateKey && File.Exists(cp.File("clearr-selfsigned.pfx")) && Clearr.Api.Certificates.Describe(self).Contains("self-signed"), "Empty path: self-signed certificate created and stored in /config");
}

try { Clearr.Api.Certificates.Load(new HttpsSettings { CertificatePath = "/nope/cert.pem" }, cp); Expect(false, "Missing certificate reported"); }
catch (ArgumentException ex) { Expect(ex.Message.Contains("not found"), "Missing certificate reported clearly"); }

try { Clearr.Api.Certificates.Load(new HttpsSettings { CertificatePath = Path.Combine(certDir, "fullchain.pem") }, cp); Expect(false, "PEM without key rejected"); }
catch (Exception ex) { Expect(ex is ArgumentException or System.Security.Cryptography.CryptographicException, "PEM without its key rejected: " + ex.Message.Split('.')[0]); }
var appThread = new Thread(() => { try { typeof(Clearr.Api.AuthService).Assembly.EntryPoint!.Invoke(null, new object[] { Array.Empty<string>() }); } catch (Exception ex) { Console.WriteLine("APP CRASHED: " + (ex.InnerException ?? ex)); } }) { IsBackground = true };
appThread.Start();
var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:16565") };
http.DefaultRequestHeaders.Add("X-Clearr-Request", "1");
for (var i = 0; i < 150; i++)
{
    try { if ((await http.GetStringAsync("/ping")) == "ok") break; } catch { }
    await Task.Delay(200);
}

var insecure = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true }) { BaseAddress = new Uri("https://127.0.0.1:16566") };
for (var i = 0; i < 150; i++)
{
    try { if ((await insecure.GetStringAsync("/ping")) == "ok") break; } catch (HttpRequestException) { }
    await Task.Delay(200);
}

Expect((await insecure.GetStringAsync("/ping")) == "ok", "HTTPS works on its own port (self-signed)");
var stj = (await http.GetFromJsonAsync<JsonObject>("/api/status"))!;
Expect(stj["https"]!["active"]!.GetValue<bool>() && !stj["https"]!["restartNeeded"]!.GetValue<bool>(), "Status reports HTTPS active, no restart needed");
var html = await http.GetStringAsync("/");
Expect(html.Contains("<title>Clearr</title>"), "Web UI served");
await Task.Delay(1500); // let the log writer catch up
var logsJson = (await http.GetFromJsonAsync<JsonObject>("/api/logs"))!;
Expect(logsJson["lines"]!.AsArray().Any(l => l!.GetValue<string>().Contains("|Info|Startup|Clearr ")) && logsJson["files"]!.AsArray().Any(f => f!["name"]!.GetValue<string>() == "clearr.txt"), "Logs page: startup line written to /config/logs/clearr.txt");
Expect((await http.GetAsync("/api/logs/clearr.txt")).IsSuccessStatusCode && (await http.GetAsync("/api/logs/..%2Fsettings.json")).StatusCode == HttpStatusCode.NotFound && (await http.GetAsync("/api/logs/api.key")).StatusCode == HttpStatusCode.NotFound, "Log download works, and can't reach other files");
var rep = await http.GetAsync("/api/report");
Expect(rep.IsSuccessStatusCode, "No password: API open");
var rjson = JsonNode.Parse(await rep.Content.ReadAsStringAsync());
Expect(rjson!["shows"]!.AsArray().Count == 6 && rjson["shows"]![0]!["users"] != null, "Report endpoint returns camelCase shows");
// ---------------------------------------------------------------- security
var page = await http.GetAsync("/");
Expect(page.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.First().Contains("frame-ancestors 'none'") && page.Headers.Contains("X-Content-Type-Options"), "Security headers sent (CSP, nosniff)");
var bare = new HttpClient { BaseAddress = http.BaseAddress };
var csrf = await bare.PostAsync("/api/cleanup?dryRun=false", null);
Expect(csrf.StatusCode == HttpStatusCode.Forbidden && w.Log.Count(l => l.StartsWith("DELETE")) == 8, "Cross-site protection: a POST without Clearr's header is refused (403)");
var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/keep") { Content = JsonContent.Create(new { id = "x", kind = "show" }) };
foreign.Headers.Add("X-Clearr-Request", "1");
foreign.Headers.Add("Origin", "https://evil.example");
Expect((await bare.SendAsync(foreign)).StatusCode == HttpStatusCode.Forbidden, "Cross-site protection: a request from another site's page is refused");
Expect((await bare.GetAsync("/api/history")).IsSuccessStatusCode, "Reading still works without the header (no password set, local address)");
var proxied = new HttpRequestMessage(HttpMethod.Get, "/api/history");
proxied.Headers.Add("X-Forwarded-For", "203.0.113.50");
Expect((await bare.SendAsync(proxied)).StatusCode == HttpStatusCode.Unauthorized, "Behind a reverse proxy: an internet visitor is still refused while no password is set");
var proxiedLan = new HttpRequestMessage(HttpMethod.Get, "/api/history");
proxiedLan.Headers.Add("X-Forwarded-For", "192.168.1.30");
Expect((await bare.SendAsync(proxiedLan)).IsSuccessStatusCode, "Behind a reverse proxy: a visitor on the local network is let in");
var proxiedSave = new HttpRequestMessage(HttpMethod.Post, "/api/cleanup?dryRun=true");
proxiedSave.Headers.Add("X-Clearr-Request", "1");
proxiedSave.Headers.Add("X-Forwarded-Host", "clearr.example.com");
proxiedSave.Headers.Add("X-Forwarded-Proto", "https");
proxiedSave.Headers.Add("Origin", "https://clearr.example.com");
Expect((await bare.SendAsync(proxiedSave)).IsSuccessStatusCode, "Behind a reverse proxy on its own domain: saving from the page works (Origin matches the forwarded host)");

var guard = await http.PostAsync("/api/cleanup?dryRun=false", null);
Console.WriteLine($"  guard: {(int)guard.StatusCode} deletes={w.Log.Count(l => l.StartsWith("DELETE"))}");
Expect(guard.StatusCode == HttpStatusCode.Conflict && w.Log.Count(l => l.StartsWith("DELETE")) == 8, "HTTP: real cleanup refused in DryRun mode (409), nothing deleted");
var test = await (await http.PostAsJsonAsync("/api/test/sonarr", new { url = url.Replace("http://", "") + "/sonarr", apiKey = "sonarr-key" })).Content.ReadFromJsonAsync<JsonObject>();
Expect(test!["ok"]!.GetValue<bool>() && test["message"]!.GetValue<string>().Contains("4.0.20"), "Test connection works without http://");
var bad = await (await http.PostAsJsonAsync("/api/test/jellyfin", new { url = url + "/jf", apiKey = "wrong" })).Content.ReadFromJsonAsync<JsonObject>();
Expect(!bad!["ok"]!.GetValue<bool>() && bad["message"]!.GetValue<string>().Contains("401"), "Wrong Jellyfin key reported");

var cur = (await http.GetFromJsonAsync<JsonObject>("/api/settings"))!;
var apiKey = cur["apiKey"]!.GetValue<string>();

// Settings → Backup over HTTP, and Reset to defaults making a backup first.
var defaults = (await http.GetFromJsonAsync<JsonObject>("/api/settings/defaults"))!;
Expect(defaults["graceDays"]!.GetValue<int>() == 7 && defaults["passwordHash"]!.GetValue<string>() == "", "Defaults are available for Reset to defaults");
var made = (await (await http.PostAsync("/api/backups", null)).Content.ReadFromJsonAsync<JsonObject>())!;
var madeName = made["name"]!.GetValue<string>();
var listed = (await http.GetFromJsonAsync<JsonArray>("/api/backups"))!;
var stored = await http.GetStringAsync("/api/backups/" + madeName);
Expect(made["kind"]!.GetValue<string>() == "manual" && listed.Any(b => b!["name"]!.GetValue<string>() == madeName) && stored.Contains("clearrBackup"), "Backup now, listed and downloadable");
var graceBefore = cur["settings"]!["graceDays"]!.GetValue<int>();
var changed = cur["settings"]!.DeepClone();
changed["graceDays"] = graceBefore + 5;
Expect((await http.PutAsJsonAsync("/api/settings", new JsonObject { ["settings"] = changed, ["backupFirst"] = true })).IsSuccessStatusCode
    && (await http.GetFromJsonAsync<JsonArray>("/api/backups"))!.Any(b => b!["kind"]!.GetValue<string>() == "before-reset"), "Saving after Reset to defaults makes a backup first");
var restored = await http.PostAsync("/api/backups/" + madeName + "/restore", null);
var afterRestore = (await http.GetFromJsonAsync<JsonObject>("/api/settings"))!;
Expect(restored.IsSuccessStatusCode && afterRestore["settings"]!["graceDays"]!.GetValue<int>() == graceBefore
    && (await http.GetFromJsonAsync<JsonArray>("/api/backups"))!.Any(b => b!["kind"]!.GetValue<string>() == "before-restore"), "Restoring a stored backup brings the settings back, after a backup of the current ones");
Expect((await http.GetAsync("/api/backups/..%2Fsettings.json")).StatusCode == HttpStatusCode.NotFound && (await http.DeleteAsync("/api/backups/" + madeName)).IsSuccessStatusCode, "Backups: only backup files are served; delete works");
var badCert = cur["settings"]!.DeepClone();
badCert["https"]!["certificatePath"] = "/missing/fullchain.pem";
var badPut = await http.PutAsJsonAsync("/api/settings", new JsonObject { ["settings"] = badCert });
Expect(badPut.StatusCode == HttpStatusCode.BadRequest && (await badPut.Content.ReadAsStringAsync()).Contains("not found"), "Saving HTTPS with a missing certificate is refused");
var put = await http.PutAsJsonAsync("/api/settings", new JsonObject { ["settings"] = cur["settings"]!.DeepClone(), ["newPassword"] = "hunter22" });
Expect(put.IsSuccessStatusCode, "Password set");
var anon = new HttpClient { BaseAddress = http.BaseAddress };
anon.DefaultRequestHeaders.Add("X-Clearr-Request", "1");
Expect((await anon.GetAsync("/api/report")).StatusCode == HttpStatusCode.Unauthorized, "With password: API needs sign-in");
Expect((await anon.GetAsync("/api/status")).IsSuccessStatusCode && (await anon.GetAsync("/")).IsSuccessStatusCode, "Status and UI still load for the sign-in page");
Expect((await anon.PostAsJsonAsync("/api/login", new { password = "nope" })).StatusCode == HttpStatusCode.Unauthorized, "Wrong password rejected");
var cookies = new CookieContainer();
var user = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = http.BaseAddress };
user.DefaultRequestHeaders.Add("X-Clearr-Request", "1");
Expect((await user.PostAsJsonAsync("/api/login", new { password = "hunter22" })).IsSuccessStatusCode && (await user.GetAsync("/api/history")).IsSuccessStatusCode, "Right password: signed in");
var keyed = new HttpRequestMessage(HttpMethod.Get, "/api/history");
keyed.Headers.Add("X-Api-Key", apiKey);
Expect((await anon.SendAsync(keyed)).IsSuccessStatusCode, "API key header works");
var keyedPost = new HttpRequestMessage(HttpMethod.Post, "/api/cleanup?dryRun=true");
keyedPost.Headers.Add("X-Api-Key", apiKey);
Expect((await bare.SendAsync(keyedPost)).IsSuccessStatusCode, "Scripts with the API key don't need Clearr's header");
var mode = System.IO.File.GetUnixFileMode(Path.Combine(appDir, "settings.json"));
Expect(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite) && System.IO.File.GetUnixFileMode(Path.Combine(appDir, "api.key")) == mode, "settings.json and api.key are readable by Clearr's user only (600)");

// Changing the password signs out existing sessions.
var settingsNow = (await user.GetFromJsonAsync<JsonObject>("/api/settings"))!;
Expect((await user.PutAsJsonAsync("/api/settings", new JsonObject { ["settings"] = settingsNow["settings"]!.DeepClone(), ["newPassword"] = "correct-horse" })).IsSuccessStatusCode, "Password changed");
Expect((await user.GetAsync("/api/history")).StatusCode == HttpStatusCode.Unauthorized, "Changing the password signs out old sessions");

// Too many wrong passwords: locked out, even with the right one.
for (var i = 0; i < 5; i++)
{
    await anon.PostAsJsonAsync("/api/login", new { password = "guess" + i });
}

var locked = await anon.PostAsJsonAsync("/api/login", new { password = "correct-horse" });
Expect(locked.StatusCode == (HttpStatusCode)429, "5 wrong passwords: locked out for 10 minutes (429), even with the right one");

// Local-only access while no password is set (checked directly: tests can't connect from a public address).
var lanAuth = new Clearr.Api.AuthService(new SettingsStore(new ConfigPaths(Path.Combine(tmp, "lan"))), new ConfigPaths(Path.Combine(tmp, "lan")));
Microsoft.AspNetCore.Http.DefaultHttpContext From(string ip, string path)
{
    var c = new Microsoft.AspNetCore.Http.DefaultHttpContext();
    c.Connection.RemoteIpAddress = IPAddress.Parse(ip);
    c.Request.Path = path;
    c.Request.Method = "GET";
    return c;
}

Expect(Clearr.Api.Security.Check(From("192.168.1.20", "/api/report"), lanAuth) == null && Clearr.Api.Security.Check(From("100.101.1.2", "/api/report"), lanAuth) == null && Clearr.Api.Security.Check(From("fd00::5", "/api/report"), lanAuth) == null, "No password: LAN, Tailscale and IPv6 local addresses allowed");
Expect(Clearr.Api.Security.Check(From("203.0.113.9", "/api/report"), lanAuth) is { Status: 401 } && Clearr.Api.Security.Check(From("::ffff:8.8.8.8", "/api/settings"), lanAuth) is { Status: 401 }, "No password: internet addresses refused");
Expect(Clearr.Api.Security.Check(From("203.0.113.9", "/api/status"), lanAuth) == null, "No password: status stays reachable so the page can explain");

// The reason for something kept names what keeps it, in every language.
{
    string En(string? by) => Messages.Render(Analyzer.KeptReason(by), "en");
    Expect(En("Root folder").Contains("root folder") && En("Clearr").Contains("Keep in Clearr") && En("Sonarr tag").Contains("keep tag in Sonarr")
        && En("Radarr tag 4K").Contains("“4K” tag in Radarr") && En("Jellyfin tag").Contains("in Jellyfin") && En("Favourite").Contains("favourite") && En(null) == "Everyone finished, but it's marked keep",
        "Kept reason: names the root folder, Keep, a tag (and which) or a favourite");
    Expect(Messages.Render(Analyzer.KeptReason("Radarr tag 4K"), "sv").Contains("”4K” i Radarr") && Messages.Render(Analyzer.KeptReason("Root folder"), "sv").Contains("rotmapp"), "Kept reason: translated");
    var built = (await svc.BuildAsync(default)).Report;
    var keptReasons = built.Shows.Select(x => (x.KeptBy, x.ReasonMsg)).Concat(built.Shows.SelectMany(x => x.Seasons).Select(x => (x.KeptBy, x.ReasonMsg))).Concat(built.Movies.Select(x => (x.KeptBy, x.ReasonMsg)))
        .Where(x => x.KeptBy != null && x.ReasonMsg?.Code.StartsWith("reason.kept", StringComparison.Ordinal) == true).ToList();
    Expect(keptReasons.Count > 0 && keptReasons.All(x => x.ReasonMsg!.Code != "reason.kept"), $"Kept reason: reports use the specific wording ({keptReasons.Count} kept items checked)");
}

// A scheduled run that can't reach a server (it's restarting, say) is tried again after 30 minutes, up to 3 times.
{
    var retryDir = Path.Combine(tmp, "retry");
    var retrySettings = new SettingsStore(new ConfigPaths(retryDir));
    retrySettings.Save(new ClearrSettings { Jellyfin = new() { Url = "http://127.0.0.1:1", ApiKey = "jf-key" }, ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Off, ShowsScheduleTime = "04:00" });
    using var retryEngine = new ClearrEngine(factory, retrySettings.Get, new JellyfinApiSource(factory, retrySettings.Get), keep, new HistoryStore(new ConfigPaths(retryDir)), NullLogger.Instance);
    var schedLog = new CapturingLogger<Clearr.Api.Scheduler>();
    var sched = new Clearr.Api.Scheduler(retryEngine, retrySettings, schedLog);
    var night = DateTime.Today.AddDays(1).AddHours(4).AddMinutes(1);
    int Runs() => schedLog.Lines.Count(l => l.Contains("Scheduled Shows cleanup (Delete)", StringComparison.Ordinal));
    var at = night;
    sched.Clock = () => at;
    await sched.TickAsync(default);
    var first = Runs();
    at = night.AddMinutes(20);
    await sched.TickAsync(default);
    var early = Runs();
    for (var i = 1; i <= 5; i++)
    {
        at = night.AddMinutes((30 * i) + 1);
        await sched.TickAsync(default);
    }

    Expect(first == 1 && early == 1 && Runs() == 4 && schedLog.Lines.Count(l => l.StartsWith("Warning|", StringComparison.Ordinal)) == 4 && !schedLog.Lines.Any(l => l.StartsWith("Error|", StringComparison.Ordinal))
        && schedLog.Lines.Any(l => l.Contains("Trying again at 04:31 (1 of 3 retries)", StringComparison.Ordinal)) && schedLog.Lines.Any(l => l.Contains("No more retries", StringComparison.Ordinal)),
        $"Scheduler: a run that can't reach Jellyfin is retried every 30 minutes, 3 times, then waits for the next day ({Runs()} runs)");
    Expect(ClearrEngine.IsUnreachable(new ApiException("x")) && ClearrEngine.IsUnreachable(new ApiException("x", 503)) && !ClearrEngine.IsUnreachable(new ApiException("x", 401))
        && !ClearrEngine.IsUnreachable(new ApiException("x", 404)) && !ClearrEngine.IsUnreachable(new InvalidOperationException()),
        "Scheduler: only unreachable servers, timeouts and server errors are retried (not a wrong API key or a bug)");
}

// Debug logging: every call to the servers and every decision is logged, and no API key ever is.
{
    var cap = new CapturingLogger();
    using var logged = new ClearrEngine(factory, settings.Get, new JellyfinApiSource(factory, settings.Get, cap), keep, new HistoryStore(new ConfigPaths(Path.Combine(tmp, "debuglog"))), cap);
    await logged.CleanupAsync(dryRun: true, record: false, default);
    var debug = cap.Lines.Where(l => l.StartsWith("Debug|", StringComparison.Ordinal)).ToList();
    Expect(debug.Any(l => l.Contains("Jellyfin GET ") && l.Contains("→ 200")) && debug.Any(l => l.Contains("Sonarr GET ")) && debug.Any(l => l.Contains("Radarr GET ")),
        "Debug log: calls to Jellyfin, Sonarr and Radarr are logged with their answer");
    Expect(debug.Any(l => l.StartsWith("Debug|Show ", StringComparison.Ordinal)) && debug.Any(l => l.StartsWith("Debug|Movie ", StringComparison.Ordinal)) && debug.Any(l => l.Contains(": kept by ")) && debug.Any(l => l.Contains(": ready, remove via ")),
        "Debug log: every show and movie decision is logged with its reason");
    Expect(!cap.Lines.Any(l => l.Contains("jf-key") || l.Contains("sonarr-key") || l.Contains("radarr-key")), "Debug log: API keys never appear in the log");
    Expect(Clearr.Clients.HttpApi.Redact("Items?api_key=secret&UserId=1&ApiKey=x&token=y") == "Items?api_key=***&UserId=1&ApiKey=***&token=***", "Debug log: keys in a query string are hidden");
}

fails += await SafetyTests.RunAsync();
fails += await StorageTests.RunAsync();
fails += await PerfTests.RunAsync();
await fake.StopAsync();
Console.WriteLine(fails == 0 ? "\nALL PASSED" : $"\n{fails} FAILED");
try { Directory.Delete(tmp, true); } catch { }
return fails == 0 ? 0 : 1;
