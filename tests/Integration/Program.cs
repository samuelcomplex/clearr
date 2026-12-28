// End-to-end check against REAL Jellyfin, Sonarr and Radarr containers sharing a media folder.
// Started by .github/workflows/compatibility.yml. Env: JELLYFIN_URL, SONARR_URL, SONARR_API_KEY, RADARR_URL, RADARR_API_KEY, MEDIA_DIR; optional SEERR_URL, SEERR_JELLYFIN_HOST.
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Clearr.Core;
using Clearr.Storage;
using Microsoft.Extensions.Logging.Abstractions;

var jfUrl = Env("JELLYFIN_URL");
var sonarrUrl = Env("SONARR_URL");
var sonarrKey = Env("SONARR_API_KEY");
var radarrUrl = Env("RADARR_URL");
var radarrKey = Env("RADARR_API_KEY");
var media = Env("MEDIA_DIR");
const string ShowFolder = "Breaking Bad (2008) [tmdbid-1396]";
const string MovieFolder = "The Matrix (1999) [tmdbid-603]";

var fails = 0;
void Expect(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
static string Env(string n) => Environment.GetEnvironmentVariable(n) ?? throw new Exception(n + " not set");
static async Task<T> Poll<T>(string what, Func<Task<T?>> f, int seconds = 300) where T : class
{
    var until = DateTime.UtcNow.AddSeconds(seconds);
    Exception? last = null;
    while (DateTime.UtcNow < until)
    {
        try { var r = await f(); if (r != null) return r; } catch (Exception ex) { last = ex; }
        await Task.Delay(3000);
    }
    throw new TimeoutException($"Timed out waiting for {what}" + (last != null ? $" ({last.Message})" : ""));
}

// ------------------------------------------------------------------ Jellyfin first-run setup
var jf = new HttpClient { BaseAddress = new Uri(jfUrl.TrimEnd('/') + "/") };
const string Client = "MediaBrowser Client=\"Clearr CI\", Device=\"CI\", DeviceId=\"clearr-ci\", Version=\"1.0\"";
jf.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", Client);

var info = await Poll("Jellyfin to start", async () => { var r = await jf.GetAsync("System/Info/Public"); return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<JsonObject>() : null; });
Console.WriteLine("Jellyfin " + info["Version"]);
(await jf.PostAsJsonAsync("Startup/Configuration", new { UICulture = "en-US", MetadataCountryCode = "US", PreferredMetadataLanguage = "en" })).EnsureSuccessStatusCode();
await jf.GetAsync("Startup/User");
(await jf.PostAsJsonAsync("Startup/User", new { Name = "anna", Password = "ci-pass-1" })).EnsureSuccessStatusCode();
(await jf.PostAsync("Startup/Complete", null)).EnsureSuccessStatusCode();

var auth = await Poll("Jellyfin login", async () =>
{
    var r = await jf.PostAsJsonAsync("Users/AuthenticateByName", new { Username = "anna", Pw = "ci-pass-1" });
    return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<JsonObject>() : null;
}, 60);
var token = auth["AccessToken"]!.GetValue<string>();
var annaId = auth["User"]!["Id"]!.GetValue<string>();
jf.DefaultRequestHeaders.Remove("Authorization");
jf.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", Client + $", Token=\"{token}\"");

var bjorn = await (await jf.PostAsJsonAsync("Users/New", new { Name = "bjorn", Password = "ci-pass-2" })).Content.ReadFromJsonAsync<JsonObject>();
var bjornId = bjorn!["Id"]!.GetValue<string>();
(await jf.PostAsync("Auth/Keys?app=clearr", null)).EnsureSuccessStatusCode();
var keys = await jf.GetFromJsonAsync<JsonObject>("Auth/Keys");
var jfKey = keys!["Items"]!.AsArray().Last()!["AccessToken"]!.GetValue<string>();

(await jf.PostAsync("Library/VirtualFolders?name=TV&collectionType=tvshows&paths=/media/tv&refreshLibrary=false", null)).EnsureSuccessStatusCode();
(await jf.PostAsync("Library/VirtualFolders?name=Movies&collectionType=movies&paths=/media/movies&refreshLibrary=false", null)).EnsureSuccessStatusCode();
(await jf.PostAsync("Library/Refresh", null)).EnsureSuccessStatusCode();

var episodes = await Poll("Jellyfin to scan 3 episodes and 1 movie", async () =>
{
    var e = await jf.GetFromJsonAsync<JsonObject>("Items?Recursive=true&IncludeItemTypes=Episode&Fields=ProviderIds");
    var m = await jf.GetFromJsonAsync<JsonObject>("Items?Recursive=true&IncludeItemTypes=Movie");
    // Wait for season numbers too: Jellyfin lists episodes before it has finished reading them.
    var items = e!["Items"]!.AsArray();
    return items.Count >= 3 && items.All(x => x?["ParentIndexNumber"] != null) && m!["Items"]!.AsArray().Count >= 1 ? items : null;
});
var movieItem = (await jf.GetFromJsonAsync<JsonObject>("Items?Recursive=true&IncludeItemTypes=Movie"))!["Items"]![0]!;
var s1 = episodes.Where(e => e!["ParentIndexNumber"]?.GetValue<int>() == 1).Select(e => e!["Id"]!.GetValue<string>()).ToList();
Expect(s1.Count == 2, "Jellyfin scanned season 1 (2 episodes) and season 2");

foreach (var user in new[] { annaId, bjornId })
{
    foreach (var id in s1)
    {
        (await jf.PostAsync($"UserPlayedItems/{id}?userId={user}", null)).EnsureSuccessStatusCode();
    }
}

(await jf.PostAsync($"UserPlayedItems/{movieItem["Id"]}?userId={annaId}", null)).EnsureSuccessStatusCode();

// ------------------------------------------------------------------ Sonarr / Radarr: add + import existing files
HttpClient Arr(string url, string key)
{
    var c = new HttpClient { BaseAddress = new Uri(url.TrimEnd('/') + "/") };
    c.DefaultRequestHeaders.Add("X-Api-Key", key);
    return c;
}

var sonarr = Arr(sonarrUrl, sonarrKey);
var radarr = Arr(radarrUrl, radarrKey);
Console.WriteLine("Sonarr " + (await sonarr.GetFromJsonAsync<JsonObject>("api/v3/system/status"))!["version"] + ", Radarr " + (await radarr.GetFromJsonAsync<JsonObject>("api/v3/system/status"))!["version"]);

await sonarr.PostAsJsonAsync("api/v3/rootfolder", new { path = "/tv" });
var sProfile = (await sonarr.GetFromJsonAsync<JsonArray>("api/v3/qualityprofile"))![0]!["id"]!.GetValue<int>();
var bb = (JsonObject)(await sonarr.GetFromJsonAsync<JsonArray>("api/v3/series/lookup?term=tvdb:81189"))![0]!.DeepClone();
bb["qualityProfileId"] = sProfile;
bb["path"] = "/tv/" + ShowFolder;
bb["monitored"] = true;
bb["seasonFolder"] = true;
bb["addOptions"] = new JsonObject { ["monitor"] = "all", ["searchForMissingEpisodes"] = false };
var added = await sonarr.PostAsync("api/v3/series", new StringContent(bb.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
if (!added.IsSuccessStatusCode) Console.WriteLine(await added.Content.ReadAsStringAsync());
added.EnsureSuccessStatusCode();
var seriesId = (await added.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<int>();
// Import the existing files explicitly (like Activity → Manual Import in the UI): episode + quality per file.
var sQualities = await sonarr.GetFromJsonAsync<JsonArray>("api/v3/qualitydefinition");
var hdtv720 = sQualities!.First(q => q!["quality"]!["name"]!.GetValue<string>() == "HDTV-720p")!["quality"]!.DeepClone();
var allEpisodes = await Poll("Sonarr to load the episode list", async () =>
{
    var eps = await sonarr.GetFromJsonAsync<JsonArray>($"api/v3/episode?seriesId={seriesId}");
    return eps!.Count > 10 ? eps : null;
});
// Adding the series starts a refresh and disk scan. Importing while that scan runs can leave a file that no episode
// points to (Sonarr's cleanup reads the file list before the episodes), so wait until Sonarr is idle.
await Poll("Sonarr to finish adding the series", async () =>
{
    var series = await sonarr.GetFromJsonAsync<JsonObject>($"api/v3/series/{seriesId}");
    var commands = await sonarr.GetFromJsonAsync<JsonArray>("api/v3/command");
    var busy = commands!.Any(c => c!["status"]!.GetValue<string>() is "queued" or "started");
    return series!["addOptions"] == null && !busy ? series : null;
}, 120);
var showDir = Path.Combine(media, "tv", ShowFolder);
var importFiles = new JsonArray();
foreach (var file in Directory.GetFiles(showDir, "*.mkv", SearchOption.AllDirectories))
{
    var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file), @"S(\d+)E(\d+)");
    var (sn, en) = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
    var ep = allEpisodes.First(e => e!["seasonNumber"]!.GetValue<int>() == sn && e["episodeNumber"]!.GetValue<int>() == en)!;
    importFiles.Add(new JsonObject
    {
        ["path"] = "/tv/" + ShowFolder + "/" + Path.GetRelativePath(showDir, file).Replace('\\', '/'),
        ["seriesId"] = seriesId,
        ["episodeIds"] = new JsonArray(ep["id"]!.GetValue<int>()),
        ["quality"] = new JsonObject { ["quality"] = hdtv720.DeepClone(), ["revision"] = new JsonObject { ["version"] = 1, ["real"] = 0, ["isRepack"] = false } },
        ["languages"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "English" }),
        ["releaseGroup"] = "",
        ["indexerFlags"] = 0,
        ["releaseType"] = "singleEpisode",
    });
}

(await sonarr.PostAsync("api/v3/command", new StringContent(new JsonObject { ["name"] = "ManualImport", ["importMode"] = "auto", ["files"] = importFiles }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
await Poll("Sonarr to import the 3 episode files", async () =>
{
    var files = await sonarr.GetFromJsonAsync<JsonArray>($"api/v3/episodefile?seriesId={seriesId}");
    return files!.Count >= 3 ? files : null;
}, 120);
await Poll("Sonarr to link the 3 files to their episodes", async () =>
{
    var eps = await sonarr.GetFromJsonAsync<JsonArray>($"api/v3/episode?seriesId={seriesId}");
    return eps!.Count(e => e!["hasFile"]!.GetValue<bool>()) >= 3 ? eps : null;
}, 60);
Expect(Directory.GetFiles(showDir, "*.mkv", SearchOption.AllDirectories).Length == 3, "Sonarr imported the files in place");

await radarr.PostAsJsonAsync("api/v3/rootfolder", new { path = "/movies" });
var rProfile = (await radarr.GetFromJsonAsync<JsonArray>("api/v3/qualityprofile"))![0]!["id"]!.GetValue<int>();
var matrix = (JsonObject)(await radarr.GetFromJsonAsync<JsonNode>("api/v3/movie/lookup/tmdb?tmdbId=603"))!.DeepClone();
matrix["qualityProfileId"] = rProfile;
matrix["path"] = "/movies/" + MovieFolder;
matrix["monitored"] = true;
matrix["minimumAvailability"] = "released";
matrix["addOptions"] = new JsonObject { ["searchForMovie"] = false };
var addedMovie = await radarr.PostAsync("api/v3/movie", new StringContent(matrix.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
if (!addedMovie.IsSuccessStatusCode) Console.WriteLine(await addedMovie.Content.ReadAsStringAsync());
addedMovie.EnsureSuccessStatusCode();
var movieId = (await addedMovie.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<int>();
var rQualities = await radarr.GetFromJsonAsync<JsonArray>("api/v3/qualitydefinition");
var bluray1080 = rQualities!.First(q => q!["quality"]!["name"]!.GetValue<string>() == "Bluray-1080p")!["quality"]!.DeepClone();
var movieDir = Path.Combine(media, "movies", MovieFolder);
var movieFile = Directory.GetFiles(movieDir, "*.mkv").Single();
var rFiles = new JsonArray(new JsonObject
{
    ["path"] = "/movies/" + MovieFolder + "/" + Path.GetFileName(movieFile),
    ["movieId"] = movieId,
    ["quality"] = new JsonObject { ["quality"] = bluray1080, ["revision"] = new JsonObject { ["version"] = 1, ["real"] = 0, ["isRepack"] = false } },
    ["languages"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "English" }),
    ["releaseGroup"] = "",
    ["indexerFlags"] = 0,
});
(await radarr.PostAsync("api/v3/command", new StringContent(new JsonObject { ["name"] = "ManualImport", ["importMode"] = "auto", ["files"] = rFiles }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
await Poll("Radarr to import the movie file", async () =>
{
    var m = await radarr.GetFromJsonAsync<JsonObject>($"api/v3/movie/{movieId}");
    return m!["hasFile"]!.GetValue<bool>() ? m : null;
}, 120);

// ------------------------------------------------------------------ Seerr (optional: SEERR_URL, SEERR_JELLYFIN_HOST)
var seerrUrl = Environment.GetEnvironmentVariable("SEERR_URL");
string? seerrKey = null;
HttpClient? seerr = null;
if (!string.IsNullOrEmpty(seerrUrl))
{
    var cookies = new System.Net.CookieContainer();
    seerr = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = new Uri(seerrUrl.TrimEnd('/') + "/") };
    var status = await Poll("Seerr to start", async () => { var r = await seerr.GetAsync("api/v1/status"); return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<JsonObject>() : null; });
    Console.WriteLine("Seerr " + status["version"]);

    // First-run setup: sign in with the Jellyfin admin (this connects Seerr to Jellyfin), pick the libraries, scan, finish.
    var jfHost = Environment.GetEnvironmentVariable("SEERR_JELLYFIN_HOST") ?? "host.docker.internal";
    var login = await seerr.PostAsJsonAsync("api/v1/auth/jellyfin", new { username = "anna", password = "ci-pass-1", hostname = jfHost, port = 8096, useSsl = false, urlBase = "", email = "anna@example.com", serverType = 2 });
    if (!login.IsSuccessStatusCode)
    {
        Console.WriteLine("  Seerr login (new form) said " + (int)login.StatusCode + ": " + await login.Content.ReadAsStringAsync());
        login = await seerr.PostAsJsonAsync("api/v1/auth/jellyfin", new { username = "anna", password = "ci-pass-1", hostname = $"http://{jfHost}:8096", email = "anna@example.com" });
    }

    Expect(login.IsSuccessStatusCode, "Seerr: set up with the Jellyfin admin (" + (int)login.StatusCode + ")");
    var libs = await Poll("Seerr to list Jellyfin libraries", async () =>
    {
        var r = await seerr.PostAsync("api/v1/settings/jellyfin/library/sync", null);
        if (!r.IsSuccessStatusCode)
        {
            throw new Exception((int)r.StatusCode + " " + await r.Content.ReadAsStringAsync());
        }

        var l = await r.Content.ReadFromJsonAsync<JsonArray>();
        return l is { Count: > 0 } ? l : null;
    }, 60);
    foreach (var lib in libs)
    {
        (await seerr.PutAsJsonAsync($"api/v1/settings/jellyfin/library/{lib!["id"]!.GetValue<string>()}", new { enabled = true })).EnsureSuccessStatusCode();
    }

    (await seerr.PostAsJsonAsync("api/v1/settings/jellyfin/sync", new { start = true })).EnsureSuccessStatusCode();
    await Poll("Seerr to see The Matrix as available", async () =>
    {
        var m = await seerr.GetFromJsonAsync<JsonObject>("api/v1/movie/603");
        return m?["mediaInfo"]?["id"] != null ? m : null;
    }, 240);
    await seerr.PostAsync("api/v1/settings/initialize", null);
    seerrKey = (await seerr.GetFromJsonAsync<JsonObject>("api/v1/settings/main"))!["apiKey"]!.GetValue<string>();
    var seerrClient = new Clearr.Clients.SeerrClient(new HttpClient(), new ConnectionSettings { Url = seerrUrl, ApiKey = seerrKey });
    var seerrTest = await seerrClient.TestAsync(default);
    // A request for something not in the library (no Radarr is set up in Seerr, so it just stays a request).
    var req = await seerr.PostAsJsonAsync("api/v1/request", new { mediaType = "movie", mediaId = 550 });
    Console.WriteLine($"  Seerr request for TMDB 550: {(int)req.StatusCode}");
    var requests = await seerrClient.RequestsAsync(default);
    var fight = requests.FirstOrDefault(r => r.Tmdb == 550);
    Expect(fight != null && fight.Type == "movie" && fight.Names.Contains("anna", StringComparer.OrdinalIgnoreCase)
        && string.Equals((fight.JellyfinUserId ?? "").Replace("-", "", StringComparison.Ordinal), annaId.Replace("-", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase),
        $"Seerr: Clearr reads requests with the requester's Jellyfin account ({requests.Count} requests)");
    Expect(seerrTest.StartsWith("Connected to Seerr", StringComparison.Ordinal), "Seerr: Clearr's Test works with the API key (" + seerrTest + ")");
}

// ------------------------------------------------------------------ Clearr
var dir = Path.Combine(Path.GetTempPath(), "clearr-it");
var paths = new ConfigPaths(dir);
var settings = new SettingsStore(paths);
settings.Save(new ClearrSettings
{
    Jellyfin = new() { Url = jfUrl, ApiKey = jfKey },
    Sonarr = new() { Url = sonarrUrl, ApiKey = sonarrKey },
    Radarr = new() { Url = radarrUrl, ApiKey = radarrKey },
    Seerr = seerrKey != null ? new() { Url = seerrUrl!, ApiKey = seerrKey } : new(),
    GraceDays = 0,
    MaxDeleteGbPerRun = 0,
});
var svc = new ClearrEngine(new Factory(), settings.Get, new JellyfinApiSource(new Factory(), settings.Get), new KeepStore(paths), new HistoryStore(paths), NullLogger.Instance);

var (_, report, _, _) = await svc.BuildAsync(default);
foreach (var w in report.Warnings) Console.WriteLine("  warning: " + w);
var show = report.Shows.SingleOrDefault(s => s.Name.Contains("Breaking Bad"));
var movie = report.Movies.SingleOrDefault(m => m.Name.Contains("Matrix"));
Expect(report.TrackedUsers.Count == 2, "Clearr reads both Jellyfin users");
Expect(show != null && show.Managed, "Show found in Jellyfin and matched to Sonarr");
Expect(movie != null && movie.Managed, "Movie found in Jellyfin and matched to Radarr");
Expect(show?.Seasons.FirstOrDefault(x => x.Number == 1)?.Eligible == true, "Season 1 finished by everyone who started → eligible: " + show?.Seasons.FirstOrDefault(x => x.Number == 1)?.Reason);
Expect(show?.Seasons.FirstOrDefault(x => x.Number == 2)?.Eligible == false, "Season 2 nobody started → kept");
Expect(movie?.Eligible == true, "Movie finished → eligible: " + movie?.Reason);

// Leaving soon collection against the real Jellyfin Collections API (before anything is deleted).
var jfSource = new JellyfinApiSource(new Factory(), settings.Get);
var leavingIds = new[] { show!.Seasons.First(x => x.Number == 1).SeasonId, movie!.MovieId };
var (boxAdded, _, boxMissing) = await jfSource.SyncCollectionAsync("Leaving soon", leavingIds, default);
string? boxId = null;
var members = new List<string>();
for (var i = 0; i < 20 && members.Count < 2; i++)
{
    // Jellyfin fills new collections in the background, so look a few times.
    var boxsets = await jf.GetFromJsonAsync<JsonObject>("Items?Recursive=true&IncludeItemTypes=BoxSet");
    boxId = boxsets!["Items"]!.AsArray().FirstOrDefault(x => x!["Name"]?.GetValue<string>() == "Leaving soon")?["Id"]?.GetValue<string>();
    members = boxId == null ? new List<string>() : (await jf.GetFromJsonAsync<JsonObject>($"Items?ParentId={boxId}"))!["Items"]!.AsArray().Select(x => x!["Id"]!.GetValue<string>()).ToList();
    if (members.Count < 2)
    {
        await Task.Delay(3000);
    }
}

Console.WriteLine($"  collection: Clearr saw {boxAdded} added, not yet taken: {string.Join(",", boxMissing)}; Jellyfin now lists {members.Count}");
// Some Jellyfin builds don't take seasons; Clearr then lists the show (tested with the fake). That must be reported, not hidden.
var seasonRefused = members.Count == 1 && members.Contains(leavingIds[1], StringComparer.OrdinalIgnoreCase);
if (seasonRefused)
{
    Console.WriteLine("  NOTE: this Jellyfin doesn't put seasons in collections; Clearr lists the show instead");
}

Expect((members.Count == 2 && leavingIds.All(i => members.Contains(i, StringComparer.OrdinalIgnoreCase))) || seasonRefused, "Leaving soon: collection created in Jellyfin with a season and a movie (or the season reported as not taken)");
var (_, removedFromBox, _) = await jfSource.SyncCollectionAsync("Leaving soon", new[] { movie.MovieId }, default);
// Jellyfin removes collection items in the background, so give it a moment before looking.
var after = new List<string>();
for (var i = 0; i < 20; i++)
{
    after = (await jf.GetFromJsonAsync<JsonObject>($"Items?ParentId={boxId}"))!["Items"]!.AsArray().Select(x => x!["Id"]!.GetValue<string>()).ToList();
    if (after.Count <= 1)
    {
        break;
    }

    await Task.Delay(3000);
}
var (again, againRemoved, _) = await jfSource.SyncCollectionAsync("Leaving soon", new[] { movie.MovieId }, default);
Console.WriteLine($"  collection: removed {removedFromBox}, then {after.Count} left ({string.Join(",", after)}; movie {movie.MovieId}), second sync +{again} -{againRemoved}");
var boxCount = (await jf.GetFromJsonAsync<JsonObject>("Items?Recursive=true&IncludeItemTypes=BoxSet"))!["Items"]!.AsArray().Count(x => x!["Name"]?.GetValue<string>() == "Leaving soon");
Expect(removedFromBox == 1 && after.Count == 1 && again == 0 && boxCount == 1, "Leaving soon: items leave the collection, a second sync changes nothing, and there's one collection");

var dry = await svc.CleanupAsync(true, false, default);
foreach (var a in dry.Actions) Console.WriteLine($"  dry: {a.Action} {a.Title} {a.SeasonName} {a.Bytes} :: {a.Detail}");
Expect(dry.Actions.Count(a => a.Action == "WouldDelete") == 2 && dry.TotalBytes > 0, "Dry run lists season 1 and the movie with real sizes");

var s1Files = Directory.GetFiles(Path.Combine(media, "tv", ShowFolder, "Season 01"));
var s2Files = Directory.GetFiles(Path.Combine(media, "tv", ShowFolder, "Season 02"));
Expect(s1Files.Length == 2 && s2Files.Length == 1, "Dry run left files on disk");

var st = settings.Get();
st.SetModes(CleanupMode.Delete);
settings.Save(st);
var real = await svc.CleanupAsync(false, true, default);
foreach (var a in real.Actions) Console.WriteLine($"  real: {a.Action} {a.Title} {a.SeasonName} :: {a.Detail}");

Expect(!Directory.Exists(Path.Combine(media, "tv", ShowFolder, "Season 01")) || Directory.GetFiles(Path.Combine(media, "tv", ShowFolder, "Season 01"), "*.mkv").Length == 0, "Season 1 files deleted from disk by Sonarr");
Expect(Directory.GetFiles(Path.Combine(media, "tv", ShowFolder, "Season 02"), "*.mkv").Length == 1, "Season 2 file still on disk");
Expect(Directory.GetFiles(Path.Combine(media, "movies", MovieFolder), "*.mkv").Length == 0, "Movie file deleted from disk by Radarr");

var series = await sonarr.GetFromJsonAsync<JsonObject>($"api/v3/series/{seriesId}");
bool Mon(int n) => series!["seasons"]!.AsArray().First(x => x!["seasonNumber"]!.GetValue<int>() == n)!["monitored"]!.GetValue<bool>();
Expect(!Mon(1) && Mon(2) && series!["monitored"]!.GetValue<bool>(), "Sonarr: season 1 unmonitored, season 2 and the show still monitored");
var rm = await radarr.GetFromJsonAsync<JsonObject>($"api/v3/movie/{movieId}");
Expect(!rm!["monitored"]!.GetValue<bool>(), "Radarr: movie unmonitored");

if (seerr != null)
{
    var mAction = real.Actions.FirstOrDefault(a => a.Kind == "Movie");
    var afterSeerr = await seerr.GetFromJsonAsync<JsonObject>("api/v1/movie/603");
    Expect(mAction?.Parts.Any(p => p.Code == "outcome.seerrRemoved") == true && afterSeerr?["mediaInfo"]?["id"] == null, "Seerr: the removed movie is removed in Seerr too: " + mAction?.Detail);
    Expect(real.Actions.Where(a => a.Kind == "Season").All(a => a.Parts.All(p => !p.Code.StartsWith("outcome.seerr", StringComparison.Ordinal))), "Seerr: removing a season leaves Seerr alone");
}

// Daily shows use Sonarr's episode list and per-episode unmonitoring.
var sc = new Clearr.Clients.SonarrClient(new HttpClient(), new ConnectionSettings { Url = sonarrUrl, ApiKey = sonarrKey });
// Sonarr rescans the show after the deletions above, and its episode list can briefly lack file ids meanwhile.
// (Clearr itself then just skips the episode until the next run.)
Clearr.Clients.SonarrClient.SonarrEpisode? s2e = null;
for (var i = 0; i < 40 && s2e == null; i++)
{
    s2e = (await sc.EpisodesAsync(seriesId, default)).FirstOrDefault(e => e.Season == 2 && e.FileId != null);
    if (s2e == null)
    {
        await Task.Delay(3000);
    }
}

if (s2e == null)
{
    var raw = JsonNode.Parse(await sonarr.GetStringAsync($"api/v3/episode?seriesId={seriesId}"))!.AsArray()
        .Where(e => e!["seasonNumber"]!.GetValue<int>() > 0)
        .Select(e => $"S{e!["seasonNumber"]}E{e["episodeNumber"]} hasFile={e["hasFile"]} episodeFileId={e["episodeFileId"]}");
    var rawFiles = JsonNode.Parse(await sonarr.GetStringAsync($"api/v3/episodefile?seriesId={seriesId}"))!.AsArray()
        .Select(f => $"id={f!["id"]} season={f["seasonNumber"]} {f["relativePath"]}");
    Console.WriteLine("  Sonarr episodes: " + string.Join("; ", raw));
    Console.WriteLine("  Sonarr files: " + string.Join("; ", rawFiles));
}

Expect(s2e != null, "Sonarr episode list: season 2's episode has its file id");
if (s2e != null)
{
    await sc.UnmonitorEpisodesAsync(new[] { s2e.Id }, default);
    var ep = await sonarr.GetFromJsonAsync<JsonObject>($"api/v3/episode/{s2e.Id}");
    var after2 = await sonarr.GetFromJsonAsync<JsonObject>($"api/v3/series/{seriesId}");
    Expect(!ep!["monitored"]!.GetValue<bool>() && after2!["seasons"]!.AsArray().First(x => x!["seasonNumber"]!.GetValue<int>() == 2)!["monitored"]!.GetValue<bool>(), "Sonarr: one episode unmonitored, its season still monitored");
}

Console.WriteLine(fails == 0 ? "\nALL PASSED" : $"\n{fails} FAILED");
return fails == 0 ? 0 : 1;

internal class Factory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}
