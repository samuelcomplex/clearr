using Clearr.Clients;
using Microsoft.Extensions.Logging;

namespace Clearr.Core;

/// <summary>Where the library and everyone's watch state come from (Jellyfin's API in the app, Jellyfin's internals in the plugin).</summary>
public interface ILibrarySource
{
    Task<LibrarySnapshot> LoadAsync(CancellationToken ct);

    /// <summary>Ask Jellyfin to rescan after files were removed.</summary>
    Task RefreshAsync(CancellationToken ct);
}

/// <summary>A library source that can keep a Jellyfin collection in step (the Leaving soon collection).</summary>
public interface ICollectionTarget
{
    /// <summary>
    /// Makes the collection hold exactly these items (created when needed). Returns how many were added and removed,
    /// and the items Jellyfin didn't take.
    /// </summary>
    Task<(int Added, int Removed, IReadOnlyCollection<string> NotAdded)> SyncCollectionAsync(string name, IReadOnlyCollection<string> itemIds, CancellationToken ct);
}

/// <summary>What a direct (Jellyfin) removal targets: a whole show, one season, or a movie.</summary>
public record DirectTarget(string Kind, string ItemId, string? SeasonId, int? SeasonNumber);

/// <summary>Plugin only: removes items Sonarr/Radarr don't manage straight through Jellyfin.</summary>
public interface IDirectDeleter
{
    long Measure(DirectTarget target);

    /// <summary>Returns a short description of what was removed.</summary>
    string Delete(DirectTarget target);
}

public interface IKeepStore
{
    bool Contains(string id);

    void Set(string id, bool keep);
}

public interface IHistoryStore
{
    List<HistoryEntry> GetAll();

    void Add(IEnumerable<HistoryEntry> entries);
}

/// <summary>
/// Builds reports from the library + Sonarr/Radarr and carries out (or previews) cleanups.
/// Shared by the Clearr app and the Clearr Jellyfin plugin.
/// </summary>
public sealed class ClearrEngine : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IHttpClientFactory _http;
    private readonly Func<ClearrSettings> _settings;
    private readonly ILibrarySource _source;
    private readonly IKeepStore _keep;
    private readonly IHistoryStore _history;
    private readonly ILogger _log;
    private readonly IDirectDeleter? _direct;
    private (DateTime At, Built Built)? _last;

    public ClearrEngine(IHttpClientFactory http, Func<ClearrSettings> settings, ILibrarySource source, IKeepStore keep, IHistoryStore history, ILogger log, IDirectDeleter? direct = null)
    {
        _http = http;
        _settings = settings;
        _source = source;
        _keep = keep;
        _history = history;
        _log = log;
        _direct = direct;
    }

    public List<HistoryEntry> History() => _history.GetAll();

    public void Dispose() => _gate.Dispose();

    private HttpClient Http()
    {
        var c = _http.CreateClient("clearr");
        c.Timeout = TimeSpan.FromSeconds(100);
        return c;
    }

    // ---------------------------------------------------------------- report

    public record Built(LibrarySnapshot Lib, WatchReport Report, Dictionary<string, ArrItem> Sonarr, Dictionary<string, RadarrMovie> Radarr);

    public async Task<Built> BuildAsync(CancellationToken ct)
    {
        var s = _settings();
        var lib = await _source.LoadAsync(ct);
        var sonarr = new Dictionary<string, ArrItem>();
        var radarr = new Dictionary<string, RadarrMovie>();

        if (s.Sonarr.IsConfigured)
        {
            try
            {
                sonarr = await new SonarrClient(Http(), s.Sonarr, _log).IndexAsync(ct);
                lib.SonarrConnected = true;
                foreach (var show in lib.Shows)
                {
                    var hit = Match(show.ProviderIds, sonarr, "Tvdb", "Tmdb", "Imdb");
                    show.ArrId = hit?.Id;
                    show.ArrKeepTag = hit == null ? null : s.MatchKeepTag(hit.TagLabels);
                    show.ArrRootFolder = hit?.RootFolder;
                    show.ArrTags = hit?.TagLabels ?? new();
                }
            }
            catch (Exception ex) when (ex is ApiException or ArgumentException)
            {
                lib.Warnings.Add(ex.Message);
            }
        }

        if (s.Radarr.IsConfigured)
        {
            try
            {
                radarr = await new RadarrClient(Http(), s.Radarr, _log).IndexAsync(ct);
                lib.RadarrConnected = true;
                foreach (var movie in lib.Movies)
                {
                    var hit = Match(movie.ProviderIds, radarr, "Tmdb", "Imdb");
                    movie.ArrId = hit?.Item.Id;
                    movie.ArrHasFile = hit?.FileId != null;
                    movie.ArrKeepTag = hit == null ? null : s.MatchKeepTag(hit.Item.TagLabels);
                    movie.ArrRootFolder = hit?.Item.RootFolder;
                }
            }
            catch (Exception ex) when (ex is ApiException or ArgumentException)
            {
                lib.Warnings.Add(ex.Message);
            }
        }

        if (s.Seerr.IsConfigured)
        {
            try
            {
                AttachRequests(lib, await new SeerrClient(Http(), s.Seerr, _log).RequestsAsync(ct));
            }
            catch (Exception ex) when (ex is ApiException or ArgumentException)
            {
                lib.Warnings.Add(ex.Message);
            }
        }

        var report = Analyzer.Build(lib, s, _keep.Contains, DateTime.UtcNow, _direct != null);
        foreach (var w in report.Warnings)
        {
            _log.LogWarning("{Warning}", w);
        }

        _log.LogDebug("Report: {Shows} shows, {Movies} movies, {Users} tracked users", report.Shows.Count, report.Movies.Count, report.TrackedUsers.Count);
        var built = new Built(lib, report, sonarr, radarr);
        _last = (DateTime.UtcNow, built);
        return built;
    }

    /// <summary>Puts Seerr's requests on the shows and movies they're for, matching Seerr users to Jellyfin users.</summary>
    internal static void AttachRequests(LibrarySnapshot lib, List<SeerrClient.Request> requests)
    {
        static string Norm(string? id) => (id ?? "").Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        var byId = lib.Users.GroupBy(u => Norm(u.Id)).ToDictionary(g => g.Key, g => g.First());
        var byName = lib.Users.GroupBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        MediaRequest Make(SeerrClient.Request r)
        {
            var user = r.JellyfinUserId is { Length: > 0 } jid && byId.TryGetValue(Norm(jid), out var u) ? u
                : r.Names.Select(n => byName.GetValueOrDefault(n)).FirstOrDefault(x => x != null);
            return new MediaRequest { UserId = user?.Id ?? "", Name = user?.Name ?? r.Names.FirstOrDefault() ?? "?", Seasons = r.Seasons, At = r.At };
        }

        static bool Has(Dictionary<string, string> ids, string key, int? value) =>
            value is > 0 && ids.TryGetValue(key, out var v) && v == value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var r in requests)
        {
            if (r.Type == "movie")
            {
                foreach (var m in lib.Movies.Where(m => Has(m.ProviderIds, "Tmdb", r.Tmdb)))
                {
                    m.Requests.Add(Make(r));
                }
            }
            else if (r.Type == "tv")
            {
                foreach (var sh in lib.Shows.Where(x => Has(x.ProviderIds, "Tvdb", r.Tvdb) || Has(x.ProviderIds, "Tmdb", r.Tmdb)))
                {
                    sh.Requests.Add(Make(r));
                }
            }
        }
    }

    private static T? Match<T>(Dictionary<string, string> providerIds, Dictionary<string, T> index, params string[] providers)
        where T : class
    {
        foreach (var p in providers)
        {
            if (providerIds.TryGetValue(p, out var v) && index.TryGetValue(p.ToLowerInvariant() + ":" + v, out var hit))
            {
                return hit;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- keep

    public async Task<string> SetKeepAsync(string id, string kind, bool keep, CancellationToken ct)
    {
        _keep.Set(id, keep);
        var s = _settings();
        var tag = s.PrimaryKeepTag();
        if (tag.Length == 0 || kind == "season")
        {
            return keep ? "Kept" : "Removed keep";
        }

        // Mirror show/movie keeps as a tag in Sonarr/Radarr, the *arr way.
        // Only the Sonarr/Radarr ids are needed, so a recent report will do.
        try
        {
            var built = _last is { } last && DateTime.UtcNow - last.At < TimeSpan.FromMinutes(10) ? last.Built : await BuildAsync(ct);
            if (kind == "show" && built.Report.Shows.FirstOrDefault(x => x.ShowId == id) is { ArrId: int sid } && s.Sonarr.IsConfigured)
            {
                await new SonarrClient(Http(), s.Sonarr, _log).SetTagAsync(sid, tag, keep, ct);
                return keep ? "Kept (also tagged in Sonarr)" : "Removed keep (and the Sonarr tag)";
            }

            if (kind == "movie" && built.Report.Movies.FirstOrDefault(x => x.MovieId == id) is { ArrId: int mid } && s.Radarr.IsConfigured)
            {
                await new RadarrClient(Http(), s.Radarr, _log).SetTagAsync(mid, tag, keep, ct);
                return keep ? "Kept (also tagged in Radarr)" : "Removed keep (and the Radarr tag)";
            }
        }
        catch (Exception ex) when (ex is ApiException or ArgumentException)
        {
            _log.LogWarning("Keep tag not mirrored: {Message}", ex.Message);
            return (keep ? "Kept" : "Removed keep") + " in Clearr (couldn't update the *arr tag: " + ex.Message + ")";
        }

        return keep ? "Kept" : "Removed keep";
    }

    // ---------------------------------------------------------------- cleanup

    private sealed record Work(string Kind, string Title, string? SeasonName, int? SeasonNumber, Msg Reason, int? ArrId, ShowInfo? Show, RadarrMovie? Movie, DirectTarget? Direct)
    {
        /// <summary>When the last viewer finished it (oldest first when cleaning up for free space).</summary>
        public DateTime? FinishedAt { get; init; }

        public string? Root => Movie?.Item.RootFolder ?? Show?.ArrRootFolder;

        /// <summary>TMDB id, for removing it in Seerr.</summary>
        public int? Tmdb { get; init; }

        /// <summary>Who requested it in Seerr (shown in History and notifications).</summary>
        public List<string> RequestedBy { get; init; } = new();

        /// <summary>Daily shows: the one episode this removes.</summary>
        public int? EpisodeNumber { get; init; }
    }

    private static int? TmdbOf(Dictionary<string, string> ids) =>
        ids.TryGetValue("Tmdb", out var t) && int.TryParse(t, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    private static DateTime? LastFinished(IEnumerable<UserProgress> users) =>
        users.Where(u => u.FinishedAt.HasValue).Select(u => u.FinishedAt).DefaultIfEmpty(null).Max();

    /// <summary>A drive's free space during a run; removals add to it as they're planned.</summary>
    private sealed class Drive
    {
        public Drive(string path, long free)
        {
            Path = path;
            Free = free;
        }

        public string Path { get; }

        public long Free { get; set; }
    }

    private static Drive? DriveFor(string? root, List<Drive> drives)
    {
        if (root == null)
        {
            return null;
        }

        var r = root.Replace('\\', '/').TrimEnd('/') + "/";
        return drives
            .Where(d => r.StartsWith(d.Path.Replace('\\', '/').TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.Path.Length)
            .FirstOrDefault();
    }

    /// <summary>Where problems worth showing in the UI go (null = only the log).</summary>
    public Clearr.Storage.ProblemStore? Problems { get; set; }

    private void Problem(string code, Dictionary<string, object?> args)
    {
        try
        {
            Problems?.Add(new Msg(code, args));
        }
        catch (IOException ex)
        {
            _log.LogWarning("Couldn't record a problem: {Message}", ex.Message);
        }
    }

    private static Msg ScopeName(CleanupScope scope) => new(scope switch { CleanupScope.Shows => "scope.shows", CleanupScope.Movies => "scope.movies", _ => "scope.all" });

    private static CleanupScope KindOf(Work w) => w.Kind == "Movie" ? CleanupScope.Movies : CleanupScope.Shows;

    /// <summary>
    /// Previews (dryRun) or carries out a cleanup of shows, movies or both.
    /// In a real run each kind follows its own mode: Delete is removed, Dry run is only listed, Off is left out.
    /// <paramref name="byHand"/>: started from the UI (Preview / "Delete eligible now", whose list the user confirms).
    /// Only then may an item that's bigger than the per-run size limit on its own be removed; a scheduled run
    /// holds it back for the user's OK.
    /// </summary>
    public async Task<CleanupResult> CleanupAsync(bool dryRun, bool record, CancellationToken ct, CleanupScope scope = CleanupScope.All, bool byHand = false)
    {
        CleanupResult result;
        try
        {
            result = await RunCleanupAsync(dryRun, record, scope, byHand, ct);
        }
        catch (Exception ex) when (record && ex is not OperationCanceledException)
        {
            Problem("problem.runFailed", new() { ["scope"] = ScopeName(scope), ["error"] = ex.Message });
            await NotifyAsync(Notifier.ForCrash(ex, scope, NotifyLanguage()));
            throw;
        }

        if (record && Notifier.ForRun(result, scope, _settings().Notifications, NotifyLanguage()) is Notification notice)
        {
            await NotifyAsync(notice);
        }

        if (Interlocked.Exchange(ref _leaving, null) is List<string> leaving)
        {
            await SyncLeavingSoonAsync(leaving, ct);
        }

        return result;
    }

    /// <summary>
    /// Fills the report's Leaving soon list (shown at the top of the Shows and Movies pages when there's a grace period).
    /// With a free-space target, only what sits on a drive that's short of space is leaving.
    /// </summary>
    public async Task AddLeavingAsync(Built built, CancellationToken ct)
    {
        var s = _settings();
        built.Report.GraceDays = Math.Max(0, s.GraceDays);
        var entries = LeavingSoon.Entries(built.Report, s);
        if (s.FreeSpaceTargetGb > 0 && entries.Count > 0)
        {
            var target = s.FreeSpaceTargetGb * 1024L * 1024L * 1024L;
            var drives = new List<Drive>();
            foreach (var client in new ArrClientBase?[] { s.Sonarr.IsConfigured ? new SonarrClient(Http(), s.Sonarr, _log) : null, s.Radarr.IsConfigured ? new RadarrClient(Http(), s.Radarr, _log) : null })
            {
                if (client == null)
                {
                    continue;
                }

                try
                {
                    drives.AddRange((await client.DiskSpaceAsync(ct)).Where(x => !drives.Any(d => string.Equals(d.Path, x.Path, StringComparison.OrdinalIgnoreCase))).Select(x => new Drive(x.Path, x.Free)));
                }
                catch (ApiException ex)
                {
                    _log.LogWarning("Free space not available: {Message}", ex.Message);
                }
            }

            var lib = built.Lib;
            var roots = lib.Shows.Select(x => (x.Id, x.ArrRootFolder)).Concat(lib.Movies.Select(x => (x.Id, x.ArrRootFolder)))
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().ArrRootFolder, StringComparer.OrdinalIgnoreCase);
            entries = entries.Where(x => roots.TryGetValue(x.ShowId ?? x.Id, out var root) && DriveFor(root, drives) is Drive d && d.Free < target).ToList();
        }

        // Jellyfin lists what was just removed until its next library scan; that isn't leaving any more.
        var removed = LeavingSoon.Removed(History().Where(a => a.Date > DateTime.UtcNow.AddDays(-7)));
        built.Report.Leaving = entries.Where(x => !removed.Contains(LeavingSoon.Key(x))).ToList();
        var overLimit = _overLimit;
        foreach (var x in built.Report.Leaving.Where(x => overLimit.Contains(LeavingSoon.Key(x))))
        {
            x.Held = new Msg("outcome.overLimit", new() { ["gb"] = s.MaxDeleteGbPerRun });
        }
    }

    private HashSet<(string Kind, string Title, string? Season)> _overLimit = new();

    private List<string>? _leaving;
    private Dictionary<string, string> _leavingSeasonShows = new(StringComparer.OrdinalIgnoreCase);
    private bool _collectionsRefuseSeasons;

    private async Task SyncLeavingSoonAsync(List<string> ids, CancellationToken ct)
    {
        if (_source is not ICollectionTarget target)
        {
            return;
        }

        var name = (_settings().LeavingSoonName ?? "").Trim();
        try
        {
            var collection = name.Length > 0 ? name : "Leaving soon";
            List<string> AsShows(IEnumerable<string> seasons) => ids.Except(seasons, StringComparer.OrdinalIgnoreCase)
                .Concat(seasons.Where(_leavingSeasonShows.ContainsKey).Select(x => _leavingSeasonShows[x])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (_collectionsRefuseSeasons)
            {
                ids = AsShows(ids.Where(_leavingSeasonShows.ContainsKey).ToList());
            }

            _log.LogDebug("Leaving soon collection \"{Name}\": should hold {Count} items ({Seasons} seasons)", collection, ids.Count, ids.Count(_leavingSeasonShows.ContainsKey));
            var (added, removed, notAdded) = await target.SyncCollectionAsync(collection, ids, ct);

            // Jellyfin fills collections in the background. If shows or movies we just added aren't there yet,
            // it's being slow: leave it, the next run checks again, and it isn't a problem yet.
            if (notAdded.Any(x => !_leavingSeasonShows.ContainsKey(x)))
            {
                _log.LogInformation("Leaving soon collection: Jellyfin hasn't shown {Count} new items yet", notAdded.Count);
                return;
            }

            // Only seasons are missing: some Jellyfin versions don't take seasons in a collection, so list their show instead.
            // That's certain when other items went in; when only seasons were added, it's confirmed once the shows go in.
            if (notAdded.Count > 0)
            {
                var othersWentIn = added > 0;
                _log.LogWarning("Jellyfin didn't add {Count} seasons to the Leaving soon collection; listing their shows instead", notAdded.Count);
                ids = AsShows(notAdded);
                (added, removed, notAdded) = await target.SyncCollectionAsync(collection, ids, ct);
                _collectionsRefuseSeasons = othersWentIn || added > 0;
            }

            if (notAdded.Count > 0)
            {
                Problem("problem.leavingSoonNotAdded", new() { ["count"] = notAdded.Count });
            }

            _log.LogInformation("Leaving soon collection: {Count} items ({Added} added, {Removed} removed)", ids.Count, added, removed);
        }
        catch (Exception ex) when (ex is ApiException or InvalidOperationException or ArgumentException)
        {
            _log.LogWarning("Leaving soon collection not updated: {Message}", ex.Message);
            Problem("problem.leavingSoon", new() { ["error"] = ex.Message });
        }
    }

    /// <summary>Language for notifications: the Language setting, else the host's (the plugin passes Jellyfin's).</summary>
    public Func<string?> HostLanguage { get; set; } = () => null;

    private string? NotifyLanguage() =>
        _settings() is var s && s.Notifications.Language is { Length: > 0 } n ? n
        : s.Language is { Length: > 0 } l ? l
        : HostLanguage();

    private async Task NotifyAsync(Notification notice)
    {
        var n = _settings().Notifications;
        if (!n.AnyTarget)
        {
            return;
        }

        foreach (var (target, error) in await Notifier.SendAsync(_http.CreateClient("clearr"), n, notice, _log, CancellationToken.None))
        {
            if (error != null)
            {
                Problem("problem.notify", new() { ["target"] = target, ["error"] = error });
            }
        }
    }

    /// <summary>Tags from Sonarr and Radarr (empty when not connected), for suggestions in Settings.</summary>
    public async Task<(List<string> Sonarr, List<string> Radarr)> TagsAsync(CancellationToken ct)
    {
        var s = _settings();
        async Task<List<string>> Get(Func<Task<List<string>>> load)
        {
            try
            {
                return await load();
            }
            catch (Exception ex) when (ex is ApiException or ArgumentException)
            {
                _log.LogDebug("Tags not available: {Message}", ex.Message);
                return new();
            }
        }

        var sonarr = s.Sonarr.IsConfigured ? Get(() => new SonarrClient(_http.CreateClient("clearr"), s.Sonarr, _log).TagsAsync(ct)) : Task.FromResult(new List<string>());
        var radarr = s.Radarr.IsConfigured ? Get(() => new RadarrClient(_http.CreateClient("clearr"), s.Radarr, _log).TagsAsync(ct)) : Task.FromResult(new List<string>());
        return (await sonarr, await radarr);
    }

    /// <summary>Root folders from Sonarr and Radarr (empty when not connected), for the Settings page.</summary>
    public async Task<(List<string> Sonarr, List<string> Radarr)> RootFoldersAsync(CancellationToken ct)
    {
        var s = _settings();
        async Task<List<string>> Get(Func<Task<List<string>>> load)
        {
            try
            {
                return await load();
            }
            catch (Exception ex) when (ex is ApiException or ArgumentException)
            {
                _log.LogDebug("Root folders not available: {Message}", ex.Message);
                return new();
            }
        }

        var sonarr = s.Sonarr.IsConfigured ? Get(() => new SonarrClient(_http.CreateClient("clearr"), s.Sonarr, _log).RootFoldersAsync(ct)) : Task.FromResult(new List<string>());
        var radarr = s.Radarr.IsConfigured ? Get(() => new RadarrClient(_http.CreateClient("clearr"), s.Radarr, _log).RootFoldersAsync(ct)) : Task.FromResult(new List<string>());
        return (await sonarr, await radarr);
    }

    private async Task<Msg> RemoveInSeerrAsync(SeerrClient seerr, Work w, CancellationToken ct)
    {
        if (w.Tmdb is not int tmdb)
        {
            return new Msg("outcome.seerrNoId");
        }

        try
        {
            return await seerr.RemoveAsync(w.Kind == "Movie" ? "movie" : "tv", tmdb, ct) ? new Msg("outcome.seerrRemoved") : new Msg("outcome.seerrNotFound");
        }
        catch (ApiException ex)
        {
            _log.LogWarning("Seerr: couldn't remove {Title}: {Message}", w.Title, ex.Message);
            Problem("problem.seerr", new() { ["title"] = w.Title, ["error"] = ex.Message });
            return new Msg("outcome.seerrFailed", new() { ["error"] = ex.Message });
        }
    }

    /// <summary>Sends a test message to the configured targets.</summary>
    public Task<List<(string Target, string? Error)>> TestNotificationsAsync(NotificationSettings n, CancellationToken ct) =>
        Notifier.SendAsync(_http.CreateClient("clearr"), n, Notifier.Test(n.Language is { Length: > 0 } l ? l : NotifyLanguage()), _log, ct);

    /// <summary>Debug log: what this run decided for every show, season and movie in scope, and why.</summary>
    private void LogDecisions(WatchReport report, bool shows, bool movies, bool dryRun)
    {
        if (!_log.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        _log.LogDebug("Deciding ({Run}): {Shows} shows, {Movies} movies", dryRun ? "preview" : "cleanup", shows ? report.Shows.Count : 0, movies ? report.Movies.Count : 0);
        static string Verdict(bool kept, string? keptBy, bool eligible, string? via) =>
            kept ? "kept by " + (keptBy ?? "Keep") : !eligible ? "stays" : via == null ? "ready, but nothing can remove it" : "ready, remove via " + via;

        if (shows)
        {
            foreach (var sh in report.Shows)
            {
                _log.LogDebug("Show {Name}: {Verdict} ({Reason})", sh.Name, Verdict(sh.Kept, sh.KeptBy, sh.Eligible, sh.Via), sh.Reason);
                foreach (var se in sh.Seasons)
                {
                    _log.LogDebug("  {Show} {Season}: {Verdict} ({Reason})", sh.Name, se.Name, Verdict(se.Kept, se.KeptBy, se.Eligible, sh.Via), se.Reason);
                }
            }
        }

        if (movies)
        {
            foreach (var m in report.Movies)
            {
                _log.LogDebug("Movie {Name}{Year}: {Verdict} ({Reason})", m.Name, m.Year.HasValue ? $" ({m.Year})" : "", Verdict(m.Kept, m.KeptBy, m.Eligible, m.Via), m.Reason);
            }
        }
    }

    private async Task<CleanupResult> RunCleanupAsync(bool dryRun, bool record, CleanupScope scope, bool byHand, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var s = _settings();
            bool InScope(CleanupScope k) => (scope & k) != 0 && (dryRun || s.ModeFor(k) != CleanupMode.Off);
            bool Acts(CleanupScope k) => !dryRun && (scope & k) != 0 && s.ModeFor(k) == CleanupMode.Delete;
            if (!dryRun && !Acts(CleanupScope.Shows) && !Acts(CleanupScope.Movies))
            {
                var refused = scope switch
                {
                    CleanupScope.Shows => new Msg("error.refusedShows", new() { ["mode"] = ModeName(s.ShowsMode) }),
                    CleanupScope.Movies => new Msg("error.refusedMovies", new() { ["mode"] = ModeName(s.MoviesMode) }),
                    _ => new Msg("error.refusedBoth", new() { ["shows"] = ModeName(s.ShowsMode), ["movies"] = ModeName(s.MoviesMode) }),
                };
                return new CleanupResult { DryRun = true, Error = refused.ToString(), ErrorMsg = refused };
            }

            var (lib, report, _, radarrIndex) = await BuildAsync(ct);
            LogDecisions(report, InScope(CleanupScope.Shows), InScope(CleanupScope.Movies), dryRun);
            if (record)
            {
                foreach (var warning in lib.Warnings)
                {
                    Problem("problem.connection", new() { ["error"] = warning });
                }
            }
            var result = new CleanupResult { DryRun = dryRun };
            var work = new List<Work>();
            var showsById = lib.Shows.ToDictionary(x => x.Id);
            var moviesById = lib.Movies.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
            var radarrById = radarrIndex.Values.GroupBy(v => v.Item.Id).ToDictionary(g => g.Key, g => g.First());

            foreach (var sr in InScope(CleanupScope.Shows) ? report.Shows : new List<ShowReport>())
            {
                var show = showsById[sr.ShowId];
                var viaSonarr = sr.Via == "Sonarr";
                if (sr.Via == null)
                {
                    continue;
                }

                if (sr.Daily)
                {
                    if (viaSonarr)
                    {
                        work.AddRange(sr.ReadyEpisodes.Select(x => new Work("Episode", sr.Name, string.Format(System.Globalization.CultureInfo.InvariantCulture, "S{0:00}E{1:00}", x.Season, x.Number), x.Season, x.ReasonMsg!, sr.ArrId, show, null, null)
                        {
                            EpisodeNumber = x.Number,
                        }));
                    }
                }
                else if (s.DeleteShows && sr.Eligible)
                {
                    work.Add(new Work("Show", sr.Name, null, null, sr.ReasonMsg!, viaSonarr ? sr.ArrId : null, show, null, viaSonarr ? null : new DirectTarget("Show", sr.ShowId, null, null)) { FinishedAt = LastFinished(sr.Users), Tmdb = TmdbOf(show.ProviderIds), RequestedBy = sr.RequestedBy.Select(x => x.Name).ToList() });
                }
                else if (s.DeleteSeasons)
                {
                    work.AddRange(sr.Seasons.Where(x => x.Eligible && x.Number.HasValue)
                        .Select(x => new Work("Season", sr.Name, x.Name, x.Number, x.ReasonMsg!, viaSonarr ? sr.ArrId : null, show, null, viaSonarr ? null : new DirectTarget("Season", sr.ShowId, x.SeasonId, x.Number)) { FinishedAt = LastFinished(x.Users), RequestedBy = x.RequestedBy.Select(q => q.Name).ToList() }));
                }
            }

            if (InScope(CleanupScope.Movies))
            {
                foreach (var mr in report.Movies.Where(m => m.Eligible && m.Via != null))
                {
                    var title = mr.Name + (mr.Year.HasValue ? $" ({mr.Year})" : "");
                    if (mr.Via == "Radarr")
                    {
                        var rm = mr.ArrId is int rid ? radarrById.GetValueOrDefault(rid) : null;
                        work.Add(new Work("Movie", title, null, null, mr.ReasonMsg!, mr.ArrId, null, rm, null) { FinishedAt = LastFinished(mr.Users), Tmdb = moviesById.TryGetValue(mr.MovieId, out var mi) ? TmdbOf(mi.ProviderIds) : null, RequestedBy = mr.RequestedBy.Select(x => x.Name).ToList() });
                    }
                    else
                    {
                        work.Add(new Work("Movie", title, null, null, mr.ReasonMsg!, null, null, null, new DirectTarget("Movie", mr.MovieId, null, null)) { FinishedAt = LastFinished(mr.Users), Tmdb = moviesById.TryGetValue(mr.MovieId, out var mi) ? TmdbOf(mi.ProviderIds) : null, RequestedBy = mr.RequestedBy.Select(x => x.Name).ToList() });
                    }
                }
            }

            var sonarr = s.Sonarr.IsConfigured ? new SonarrClient(Http(), s.Sonarr, _log) : null;
            var radarr = s.Radarr.IsConfigured ? new RadarrClient(Http(), s.Radarr, _log) : null;
            var cap = s.MaxDeleteGbPerRun > 0 ? s.MaxDeleteGbPerRun * 1024L * 1024L * 1024L : long.MaxValue;
            var heldOverLimit = new HashSet<(string Kind, string Title, string? Season)>();

            // Free-space target: only clean up drives that need it, oldest-finished first.
            var target = s.FreeSpaceTargetGb > 0 ? s.FreeSpaceTargetGb * 1024L * 1024L * 1024L : 0;
            var drives = new List<Drive>();
            if (target > 0)
            {
                work = work.OrderBy(x => x.FinishedAt ?? DateTime.MaxValue).ToList();
                var forLeaving = record && s.LeavingSoonCollection;
                foreach (var (client, needed) in new (ArrClientBase? Client, bool Needed)[] { (sonarr, forLeaving || work.Any(x => x.Kind != "Movie")), (radarr, forLeaving || work.Any(x => x.Kind == "Movie")) })
                {
                    if (client == null || !needed)
                    {
                        continue;
                    }

                    try
                    {
                        foreach (var (path, free) in await client.DiskSpaceAsync(ct))
                        {
                            if (!drives.Any(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)))
                            {
                                drives.Add(new Drive(path, free));
                            }
                        }
                    }
                    catch (ApiException ex)
                    {
                        _log.LogWarning("Free space not available: {Message}", ex.Message);
                        Problem("problem.freeSpace", new() { ["error"] = ex.Message });
                    }
                }
            }

            // Each show's file list from Sonarr, fetched side by side (a season and its show share one list).
            var episodeFiles = new Dictionary<int, Task<List<EpisodeFile>>>();
            using var gate = new SemaphoreSlim(4, 4);
            foreach (var id in work.Where(x => x.Direct == null && x.Kind != "Movie" && x.ArrId.HasValue).Select(x => x.ArrId!.Value).Distinct())
            {
                episodeFiles[id] = FetchAsync(id);
            }

            // Daily shows: Sonarr's episode list, to find each episode's file.
            var sonarrEpisodes = new Dictionary<int, Task<List<SonarrClient.SonarrEpisode>>>();
            foreach (var id in work.Where(x => x.Kind == "Episode").Select(x => x.ArrId!.Value).Distinct())
            {
                sonarrEpisodes[id] = sonarr!.EpisodesAsync(id, ct);
            }

            async Task<List<EpisodeFile>> FetchAsync(int seriesId)
            {
                await gate.WaitAsync(ct);
                try
                {
                    return await sonarr!.EpisodeFilesAsync(seriesId, ct);
                }
                finally
                {
                    gate.Release();
                }
            }

            var seerr = s.Seerr.IsConfigured && !dryRun ? new SeerrClient(Http(), s.Seerr, _log) : null;
            long planned = 0;
            var deletedAny = false;
            var stopped = new Dictionary<CleanupScope, Msg>();

            foreach (var w in work)
            {
                ct.ThrowIfCancellationRequested();
                var entry = new HistoryEntry { Date = DateTime.UtcNow, Kind = w.Kind, Title = w.Title, SeasonName = w.SeasonName, Parts = { w.Reason } };
                if (w.RequestedBy.Count > 0)
                {
                    entry.Parts.Add(new Msg("outcome.requestedBy", new() { ["names"] = string.Join(", ", w.RequestedBy) }));
                }
                var kind = KindOf(w);
                var act = Acts(kind);

                // Safety: re-read this kind's mode before every real deletion, so switching away from Delete stops a run that's in progress.
                if (act && !stopped.ContainsKey(kind) && _settings().ModeFor(kind) is var current && current != CleanupMode.Delete)
                {
                    stopped[kind] = new Msg(kind == CleanupScope.Movies ? "outcome.stoppedMovies" : "outcome.stoppedShows", new() { ["mode"] = ModeName(current) });
                    _log.LogWarning("Cleanup of {Kind} stopped: mode changed to {Mode}", kind, current);
                }

                if (act && stopped.TryGetValue(kind, out var why))
                {
                    Skip(entry, why);
                    result.Actions.Add(entry);
                    continue;
                }

                try
                {
                    // ---- plan: what exactly would be removed, and how big is it?
                    List<EpisodeFile> files = new();
                    List<int> episodeIdsToUnmonitor = new();
                    if (w.Direct != null)
                    {
                        entry.Bytes = _direct!.Measure(w.Direct);
                    }
                    else if (w.Kind == "Movie")
                    {
                        if (w.Movie?.FileId is null)
                        {
                            Skip(entry, new Msg("outcome.noFileRadarr"));
                            result.Actions.Add(entry);
                            continue;
                        }

                        entry.Bytes = w.Movie.Size;
                    }
                    else if (w.Kind == "Episode")
                    {
                        var eps = await sonarrEpisodes[w.ArrId!.Value];
                        var ep = eps.FirstOrDefault(e => e.Season == w.SeasonNumber && e.Number == w.EpisodeNumber);
                        var fileId = ep?.FileId;
                        var file = fileId is int fid ? (await episodeFiles[w.ArrId.Value]).FirstOrDefault(f => f.Id == fid) : null;
                        if (ep == null || file == null)
                        {
                            Skip(entry, new Msg("outcome.noFilesSonarr"));
                            result.Actions.Add(entry);
                            continue;
                        }

                        // Safety: a file holding several episodes goes only when all of them are ready.
                        var ready = work.Where(x => x.Kind == "Episode" && x.ArrId == w.ArrId).Select(x => (x.SeasonNumber, x.EpisodeNumber)).ToHashSet();
                        var sharing = eps.Where(e => e.FileId == file.Id).ToList();
                        if (sharing.Any(e => !ready.Contains((e.Season, e.Number))))
                        {
                            Skip(entry, new Msg("outcome.sharedFile"));
                            result.Actions.Add(entry);
                            continue;
                        }

                        if (sharing.Any(e => e.Number < (w.EpisodeNumber ?? 0) && e.Season == w.SeasonNumber))
                        {
                            Skip(entry, new Msg("outcome.sameFile"));
                            result.Actions.Add(entry);
                            continue;
                        }

                        files = new() { file };
                        entry.Bytes = file.Size;
                        episodeIdsToUnmonitor = sharing.Select(e => e.Id).ToList();
                    }
                    else
                    {
                        var all = await episodeFiles[w.ArrId!.Value];
                        files = w.SeasonNumber is int n ? all.Where(f => f.SeasonNumber == n).ToList() : all;
                        if (files.Count == 0)
                        {
                            Skip(entry, new Msg("outcome.noFilesSonarr"));
                            result.Actions.Add(entry);
                            continue;
                        }

                        // Safety: never delete files Jellyfin hasn't seen yet (e.g. an episode that just downloaded).
                        var gap = UnseenFiles(w.Show!, files);
                        if (gap != null)
                        {
                            Skip(entry, gap);
                            result.Actions.Add(entry);
                            continue;
                        }

                        entry.Bytes = files.Sum(f => f.Size);
                    }

                    // The size limit covers what this run removes (or, in a preview, would remove).
                    if (dryRun || act)
                    {
                        Drive? drive = null;
                        if (target > 0)
                        {
                            drive = DriveFor(w.Root, drives);
                            if (drive == null)
                            {
                                Skip(entry, new Msg("outcome.driveUnknown"));
                                result.Actions.Add(entry);
                                continue;
                            }

                            if (drive.Free >= target)
                            {
                                Skip(entry, new Msg("outcome.enoughSpace", new() { ["free"] = Math.Round(drive.Free / 1073741824.0, 1), ["target"] = s.FreeSpaceTargetGb, ["drive"] = drive.Path }));
                                result.Actions.Add(entry);
                                continue;
                            }
                        }

                        // The per-run limit is strict: something bigger than it on its own waits for the user's OK
                        // ("Delete eligible now", whose list they confirm), and nothing else may push a run past it.
                        var overLimit = entry.Bytes > cap;
                        if (overLimit && !byHand)
                        {
                            Skip(entry, new Msg("outcome.overLimit", new() { ["gb"] = s.MaxDeleteGbPerRun }));
                            heldOverLimit.Add((entry.Kind, entry.Title, string.IsNullOrEmpty(entry.SeasonName) ? null : entry.SeasonName));
                            result.Actions.Add(entry);
                            continue;
                        }

                        if (!overLimit && planned + entry.Bytes > cap)
                        {
                            Skip(entry, new Msg("outcome.limit", new() { ["gb"] = s.MaxDeleteGbPerRun }));
                            result.Actions.Add(entry);
                            continue;
                        }

                        planned += entry.Bytes;
                        if (drive != null)
                        {
                            drive.Free += entry.Bytes;
                        }
                    }

                    if (!act)
                    {
                        entry.Action = "WouldDelete";
                        if (w.Direct != null)
                        {
                            entry.Parts.Add(new Msg("outcome.viaJellyfin"));
                        }

                        if (dryRun)
                        {
                            result.TotalBytes += entry.Bytes; // in a real run, the total is what was actually removed
                        }
                        result.Actions.Add(entry);
                        continue;
                    }

                    // ---- act
                    if (w.Direct != null)
                    {
                        entry.Parts.Add(Msg.Text(_direct!.Delete(w.Direct)));
                    }
                    else if (w.Kind == "Movie")
                    {
                        // Unmonitor first; if that fails nothing is deleted.
                        await radarr!.UnmonitorAsync(w.ArrId!.Value, ct);
                        await radarr.DeleteMovieFileAsync(w.Movie!.FileId!.Value, ct);
                        entry.Parts.Add(new Msg("outcome.movieDeleted"));
                    }
                    else if (w.Kind == "Episode")
                    {
                        await sonarr!.UnmonitorEpisodesAsync(episodeIdsToUnmonitor, ct);
                        await sonarr.DeleteEpisodeFileAsync(files[0].Id, ct);
                        entry.Parts.Add(new Msg("outcome.episodeDeleted"));
                    }
                    else
                    {
                        await sonarr!.UnmonitorAsync(w.ArrId!.Value, w.SeasonNumber, ct);
                        var done = 0;
                        try
                        {
                            foreach (var f in files)
                            {
                                await sonarr.DeleteEpisodeFileAsync(f.Id, ct);
                                done++;
                            }
                        }
                        catch (ApiException ex)
                        {
                            throw new ApiException($"{ex.Message} (after deleting {done} of {files.Count} files)");
                        }

                        entry.Parts.Add(new Msg(w.SeasonNumber is null ? "outcome.showDeleted" : "outcome.seasonDeleted", new() { ["files"] = files.Count }));
                    }

                    entry.Action = "Deleted";
                    result.TotalBytes += entry.Bytes;
                    deletedAny = true;
                    if (seerr != null && w.SeasonNumber is null && w.Kind is "Show" or "Movie")
                    {
                        entry.Parts.Add(await RemoveInSeerrAsync(seerr, w, ct));
                    }
                    _log.LogInformation("Clearr deleted {Kind} {Title} {Season} ({Bytes} bytes)", w.Kind, w.Title, w.SeasonName, entry.Bytes);
                }
                catch (Exception ex) when (ex is ApiException or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    entry.Action = "Failed";
                    entry.Parts = new() { Msg.Text(ex.Message) };
                    _log.LogError("Clearr failed {Kind} {Title} {Season}: {Message}", w.Kind, w.Title, w.SeasonName, ex.Message);
                }

                result.Actions.Add(entry);
            }

            var failedItems = result.Actions.Where(a => a.Action == "Failed").ToList();
            if (failedItems.Count > 0 && !dryRun)
            {
                Problem("problem.itemsFailed", new() { ["count"] = failedItems.Count, ["first"] = failedItems[0].SeasonName is { Length: > 0 } sn ? failedItems[0].Title + " – " + sn : failedItems[0].Title });
            }

            if (record && !byHand)
            {
                // What a scheduled run held back for being bigger than the limit, for the Leaving soon list.
                _overLimit = _overLimit.Where(x => !InScope(x.Kind == "Movie" ? CleanupScope.Movies : CleanupScope.Shows)).Concat(heldOverLimit).ToHashSet();
            }

            if (record && s.LeavingSoonCollection)
            {
                // With a free-space target, only what's on a drive that's still short of space is leaving.
                Func<string, bool>? needsSpace = null;
                if (target > 0)
                {
                    var roots = lib.Shows.Select(x => (x.Id, x.ArrRootFolder)).Concat(lib.Movies.Select(x => (x.Id, x.ArrRootFolder)))
                        .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().ArrRootFolder, StringComparer.OrdinalIgnoreCase);
                    needsSpace = id => roots.TryGetValue(id, out var root) && DriveFor(root, drives) is Drive d && d.Free < target;
                }

                _leaving = LeavingSoon.Items(report, s, result.Actions, needsSpace);
                _leavingSeasonShows = report.Shows.SelectMany(x => x.Seasons.Select(se => (se.SeasonId, x.ShowId)))
                    .GroupBy(x => x.SeasonId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().ShowId, StringComparer.OrdinalIgnoreCase);
            }

            // Let any file-list requests still in flight finish (their errors were reported per item above).
            await Task.WhenAll(sonarrEpisodes.Values).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            await Task.WhenAll(episodeFiles.Values).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

            if (deletedAny && s.RefreshJellyfinAfterCleanup)
            {
                try
                {
                    await _source.RefreshAsync(ct);
                }
                catch (Exception ex) when (ex is ApiException or InvalidOperationException)
                {
                    _log.LogWarning("Jellyfin refresh failed: {Message}", ex.Message);
                    Problem("problem.refresh", new() { ["error"] = ex.Message });
                }
            }

            foreach (var a in result.Actions)
            {
                a.Detail = Messages.English(a.Parts);
            }

            if (record && result.Actions.Count > 0)
            {
                _history.Add(result.Actions);
            }

            foreach (var a in result.Actions)
            {
                _log.LogDebug("{Action} {Kind} {Title} {Season} ({Bytes} bytes): {Detail}", a.Action, a.Kind, a.Title, a.SeasonName, a.Bytes, a.Detail);
            }

            _log.LogInformation(
                "{Run} finished: {Deleted} deleted, {Would} would be removed, {Skipped} held back, {Failed} failed, {Gb:0.0} GB",
                dryRun ? "Preview" : "Cleanup",
                result.Actions.Count(a => a.Action == "Deleted"),
                result.Actions.Count(a => a.Action == "WouldDelete"),
                result.Actions.Count(a => a.Action == "Skipped"),
                result.Actions.Count(a => a.Action == "Failed"),
                result.TotalBytes / 1073741824.0);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>How long a scheduled run waits before trying again after a server couldn't be reached.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(30);

    /// <summary>How many times a scheduled run is tried again after a server couldn't be reached.</summary>
    public const int MaxRetries = 3;

    /// <summary>
    /// A failure worth retrying later: a server couldn't be reached, timed out or had a server error (5xx), as when
    /// Jellyfin or Sonarr is restarting. Not a wrong API key, a bad answer or a bug: those won't fix themselves.
    /// </summary>
    public static bool IsUnreachable(Exception ex) => ex switch
    {
        ApiException a => a.Status is null or >= 500,
        HttpRequestException => true,
        _ => false,
    };

    /// <summary>What a scheduled run does in each mode: null = don't run, true = dry run, false = delete.</summary>
    public static bool? ScheduledDryRun(CleanupMode mode) => mode switch
    {
        CleanupMode.Delete => false,
        CleanupMode.DryRun => true,
        _ => null,
    };

    public static Msg ModeName(CleanupMode m) => new("modeName." + m);

    private static void Skip(HistoryEntry e, Msg why)
    {
        e.Action = "Skipped";
        e.Parts = new() { why };
    }

    /// <summary>Returns a reason if Sonarr has more files in a season than Jellyfin knows episodes.</summary>
    public static Msg? UnseenFiles(ShowInfo show, List<EpisodeFile> files)
    {
        foreach (var g in files.GroupBy(f => f.SeasonNumber))
        {
            var known = show.Seasons.Where(x => x.Number == g.Key).Sum(x => x.Episodes.Count);
            if (g.Count() > known)
            {
                return new Msg("outcome.unseen", new() { ["files"] = g.Count(), ["season"] = g.Key, ["known"] = known });
            }
        }

        return null;
    }
}

/// <summary>Reads the library through Jellyfin's web API (used by the Clearr app).</summary>
public class JellyfinApiSource : ILibrarySource, ICollectionTarget
{
    private readonly IHttpClientFactory _http;
    private readonly Func<ClearrSettings> _settings;
    private readonly ILogger? _log;

    public JellyfinApiSource(IHttpClientFactory http, Func<ClearrSettings> settings, ILogger? log = null)
    {
        _http = http;
        _settings = settings;
        _log = log;
    }

    private JellyfinClient Client()
    {
        var s = _settings();
        if (!s.Jellyfin.IsConfigured)
        {
            throw new ApiException("Jellyfin isn't set up yet. Add its URL and API key in Settings.");
        }

        var c = _http.CreateClient("clearr");
        c.Timeout = TimeSpan.FromSeconds(100);
        return new JellyfinClient(c, s.Jellyfin, _log);
    }

    public Task<LibrarySnapshot> LoadAsync(CancellationToken ct) => Client().LoadAsync(ct);

    public Task<(int Added, int Removed, IReadOnlyCollection<string> NotAdded)> SyncCollectionAsync(string name, IReadOnlyCollection<string> itemIds, CancellationToken ct) =>
        Client().SyncCollectionAsync(name, itemIds, ct);

    public Task RefreshAsync(CancellationToken ct) => Client().RefreshLibraryAsync(ct);
}

/// <summary>The shared web UI (ui/ folder), embedded so both the app and the plugin serve identical files.</summary>
public static class ClearrUi
{
    public static Stream? Open(string name) =>
        typeof(ClearrUi).Assembly.GetManifestResourceStream("ClearrUi." + Path.GetFileName(name));

    public static string ContentType(string name) => Path.GetExtension(name) switch
    {
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".json" => "application/json; charset=utf-8",
        _ => "application/octet-stream",
    };
}

/// <summary>Validation both hosts apply when settings are saved.</summary>
public static class SettingsRules
{
    private static readonly string[] TimeFormats = { "H:mm", "HH:mm" };

    public static string? Normalize(ClearrSettings s)
    {
        s.GraceDays = Math.Max(0, s.GraceDays);
        s.InactiveDays = Math.Max(1, s.InactiveDays);
        s.SampledMaxEpisodes = Math.Max(0, s.SampledMaxEpisodes);
        s.MaxDeleteGbPerRun = Math.Max(0, s.MaxDeleteGbPerRun);
        s.FreeSpaceTargetGb = Math.Max(0, s.FreeSpaceTargetGb);
        s.KeepTag = string.Join(", ", s.KeepTags());
        s.DailyTag = (s.DailyTag ?? "").Trim();
        s.ExcludedUserIds ??= new();
        s.RootFolderExceptions = (s.RootFolderExceptions ?? new()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        s.ExcludedRootFolders = (s.ExcludedRootFolders ?? new()).Select(RootFolders.Normalize).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var time in new[] { s.ShowsScheduleTime, s.MoviesScheduleTime })
        {
            if (!TimeOnly.TryParseExact((time ?? "").Trim(), TimeFormats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            {
                return "Schedule times must look like 04:00";
            }
        }

        s.ShowsScheduleTime = s.ShowsScheduleTime.Trim();
        s.MoviesScheduleTime = s.MoviesScheduleTime.Trim();
        return s.Https.Port is < 1 or > 65535 ? "HTTPS port must be between 1 and 65535" : null;
    }
}

public static class RootFolders
{
    /// <summary>Paths compare with or without a trailing slash, ignoring case.</summary>
    public static string Normalize(string? path)
    {
        var p = (path ?? "").Trim();
        return p.Length > 1 ? p.TrimEnd('/', '\\') : p;
    }

    /// <summary>Lets one show or movie go from a kept root folder (or takes the exception back).</summary>
    public static void SetException(Clearr.Storage.SettingsStore store, string id, bool letGo, bool stopAsking = false)
    {
        var s = store.Get();
        if (stopAsking)
        {
            s.ConfirmLetGo = false;
        }

        s.RootFolderExceptions ??= new();
        s.RootFolderExceptions.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (letGo)
        {
            s.RootFolderExceptions.Add(id);
        }

        store.Save(s);
    }

    public static bool Excluded(string? root, ClearrSettings s) =>
        root != null && s.ExcludedRootFolders.Count > 0
        && s.ExcludedRootFolders.Any(x => string.Equals(Normalize(x), Normalize(root), StringComparison.OrdinalIgnoreCase));
}

/// <summary>What goes in the Leaving soon collection.</summary>
/// <summary>Something on its way out, for the Leaving soon section and collection.</summary>
public sealed class LeavingEntry
{
    /// <summary>Show, Season or Movie.</summary>
    public string Kind { get; set; } = "";

    public string Id { get; set; } = "";

    /// <summary>For a season: its show.</summary>
    public string? ShowId { get; set; }

    public string Title { get; set; } = "";

    public string? SeasonName { get; set; }

    public int? Year { get; set; }

    /// <summary>The last day of its grace period (yyyy-MM-dd); null when it goes at the next cleanup.</summary>
    public string? Until { get; set; }

    public Msg? Reason { get; set; }

    public string? Via { get; set; }

    public List<RequestReport> RequestedBy { get; set; } = new();

    /// <summary>Why the scheduled runs hold it back (bigger than the per-run limit: it needs the user's OK).</summary>
    public Msg? Held { get; set; }
}

public static class LeavingSoon
{
    /// <summary>
    /// Items in a kind that's in Delete mode, that will be removed once their grace period ends, or that are
    /// ready now. Whole shows when Clearr would remove the whole show, otherwise their seasons.
    /// Soonest first: what goes at the next cleanup, then by the end of the grace period.
    /// </summary>
    public static List<LeavingEntry> Entries(WatchReport report, ClearrSettings s)
    {
        static bool Leaving(bool eligible, Msg? reason) => eligible || reason?.Code == "reason.grace";
        static string? Until(bool eligible, Msg? reason) => eligible ? null : reason?.Args.TryGetValue("until", out var u) == true ? u?.ToString() : null;
        var list = new List<LeavingEntry>();
        if (s.ShowsMode == CleanupMode.Delete)
        {
            foreach (var show in report.Shows.Where(x => x.Via != null && !x.Kept))
            {
                if (s.DeleteShows && Leaving(show.Eligible, show.ReasonMsg))
                {
                    list.Add(new LeavingEntry { Kind = "Show", Id = show.ShowId, Title = show.Name, Until = Until(show.Eligible, show.ReasonMsg), Reason = show.ReasonMsg, Via = show.Via, RequestedBy = show.RequestedBy });
                    continue;
                }

                if (s.DeleteSeasons)
                {
                    list.AddRange(show.Seasons
                        .Where(x => x.Number.HasValue && !x.Kept && Leaving(x.Eligible, x.ReasonMsg))
                        .Select(x => new LeavingEntry { Kind = "Season", Id = x.SeasonId, ShowId = show.ShowId, Title = show.Name, SeasonName = x.Name, Until = Until(x.Eligible, x.ReasonMsg), Reason = x.ReasonMsg, Via = show.Via, RequestedBy = x.RequestedBy }));
                }
            }
        }

        if (s.MoviesMode == CleanupMode.Delete)
        {
            list.AddRange(report.Movies
                .Where(m => m.Via != null && !m.Kept && Leaving(m.Eligible, m.ReasonMsg))
                .Select(m => new LeavingEntry { Kind = "Movie", Id = m.MovieId, Title = m.Name, Year = m.Year, Until = Until(m.Eligible, m.ReasonMsg), Reason = m.ReasonMsg, Via = m.Via, RequestedBy = m.RequestedBy }));
        }

        return list.OrderBy(x => x.Until ?? "").ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.SeasonName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>What history calls an item (movies carry their year in the title).</summary>
    public static (string Kind, string Title, string? Season) Key(LeavingEntry x) => x.Kind switch
    {
        "Movie" => ("Movie", x.Title + (x.Year.HasValue ? $" ({x.Year})" : ""), null),
        "Season" => ("Season", x.Title, x.SeasonName),
        _ => ("Show", x.Title, null),
    };

    public static HashSet<(string Kind, string Title, string? Season)> Removed(IEnumerable<HistoryEntry> actions) =>
        actions.Where(a => a.Action == "Deleted").Select(a => (a.Kind, a.Title, a.SeasonName)).ToHashSet();

    /// <summary>
    /// The Jellyfin ids for the Leaving soon collection: <see cref="Entries"/>, minus what this run removed and seasons
    /// Jellyfin has no item for. With a free-space target, <paramref name="needsSpace"/> says whether an item's root
    /// folder is on a drive that's below the target (after this run's removals); items elsewhere aren't leaving.
    /// </summary>
    public static List<string> Items(WatchReport report, ClearrSettings s, IEnumerable<HistoryEntry> actions, Func<string, bool>? needsSpace = null)
    {
        var removed = Removed(actions);
        return Entries(report, s)
            .Where(x => needsSpace == null || needsSpace(x.ShowId ?? x.Id))
            .Where(x => !removed.Contains(Key(x)))
            .Where(x => x.Kind != "Season" || !x.Id.Contains(':', StringComparison.Ordinal)) // seasons Jellyfin has no item for
            .Select(x => x.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
