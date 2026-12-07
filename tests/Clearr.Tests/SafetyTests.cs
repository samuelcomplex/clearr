// Deletion safety tests: every way a cleanup can run, checked against what may be deleted.
// The randomized part re-implements the rules independently and compares, so a bug in the
// Analyzer can't hide behind tests written from the same code.
using System.Text.Json.Nodes;
using Clearr.Core;
using Clearr.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Clearr.Tests;

internal static class SafetyTests
{
    private const long GB = 1024L * 1024 * 1024;

    public static async Task<int> RunAsync()
    {
        Clearr.Clients.JellyfinClient.CollectionWaitScale = 0.01;
        var fails = 0;
        void Expect(bool ok, string what)
        {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + "[safety] " + what);
            if (!ok)
            {
                fails++;
            }
        }

        AnalyzerRules(Expect);
        SettingsChecks(Expect);
        await Scenarios(Expect);
        // CLEARR_SAFETY_WORLDS lowers the count where speed matters more (mutation testing runs this once per change).
        await Randomized(Expect, worlds: int.TryParse(Environment.GetEnvironmentVariable("CLEARR_SAFETY_WORLDS"), out var n) && n > 0 ? n : 300);
        return fails;
    }

    // ------------------------------------------------------------------ fixed scenarios

    private static async Task Scenarios(Action<bool, string> expect)
    {
        Expect(ClearrEngine.ScheduledDryRun(CleanupMode.Off) == null, "Schedule: Off doesn't run at all");
        Expect(ClearrEngine.ScheduledDryRun(CleanupMode.DryRun) == true, "Schedule: Dry run only previews");
        Expect(ClearrEngine.ScheduledDryRun(CleanupMode.Delete) == false, "Schedule: only Delete deletes");

        void Expect(bool ok, string what) => expect(ok, what);

        // A world where everything is finished and eligible.
        var b = new WorldBuilder(seed: 1);
        b.User("u1", "Anna");
        var s1 = b.Show("Alpha", "Ended", new[] { 2, 2 }, inSonarr: true, gbPerFile: 2);
        var s2 = b.Show("Beta", "Ended", new[] { 3 }, inSonarr: true, gbPerFile: 1);
        var s3 = b.Show("Gamma", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var m1 = b.Movie("Delta", inRadarr: true, gb: 5);
        foreach (var s in new[] { s1, s2, s3 })
        {
            b.WatchAll("u1", s, daysAgo: 30);
        }

        b.WatchMovie("u1", m1, played: true, daysAgo: 30);
        var env = await Env.StartAsync(b.World, new ClearrSettings { ShowsMode = CleanupMode.Off, MoviesMode = CleanupMode.Off });

        // Off and DryRun: real cleanup refused through every entry point, nothing touched.
        foreach (var mode in new[] { CleanupMode.Off, CleanupMode.DryRun })
        {
            env.Mode(mode);
            var r = await env.Engine.CleanupAsync(false, true, default);
            Expect(r.ErrorMsg?.Code == "error.refusedBoth" && r.Error!.Contains(Messages.English(ClearrEngine.ModeName(mode))) && env.World.Log.Count == 0 && env.History.GetAll().Count == 0, $"{mode}: real cleanup refused, nothing changed, nothing recorded");
            var direct = await env.DirectEngine.CleanupAsync(false, true, default);
            Expect(direct.Error != null && env.Deleter.Deleted.Count == 0, $"{mode}: Jellyfin fallback refused too");
        }

        // Delete mode, but a preview: still nothing touched.
        env.Mode(CleanupMode.Delete);
        var preview = await env.Engine.CleanupAsync(true, false, default);
        Expect(preview.Actions.Count(a => a.Action == "WouldDelete") == 4 && env.World.Log.Count == 0 && env.History.GetAll().Count == 0, "Delete mode + preview: lists 4 items, changes nothing, records nothing");

        // Mode switched to Dry run while a cleanup is running: it stops before the next item.
        env.World.OnChange = line =>
        {
            if (line.StartsWith("DELETE episodefile", StringComparison.Ordinal))
            {
                env.Mode(CleanupMode.DryRun);
            }
        };
        var interrupted = await env.Engine.CleanupAsync(false, true, default);
        env.World.OnChange = null;
        var deleted = interrupted.Actions.Where(a => a.Action == "Deleted").ToList();
        Expect(deleted.Count == 1 && interrupted.Actions.Count(a => a.Action == "Skipped" && a.Detail.Contains("changed to Dry run")) == 3, "Mode changed mid-run: the item in progress finishes, the other 3 are skipped");
        Expect(env.World.EpisodeFiles.Any(f => f.SeriesId == s2.SonarrId) && env.World.EpisodeFiles.Any(f => f.SeriesId == s3.SonarrId) && env.World.RadarrMovies[m1.RadarrId!.Value]["movieFile"] != null, "Mode changed mid-run: the other shows and the movie are untouched");

        // Shows and movies follow their own modes.
        var bk = new WorldBuilder(seed: 5);
        bk.User("u1", "Anna");
        var ks1 = bk.Show("Kind Show", "Ended", new[] { 2 }, inSonarr: true, gbPerFile: 3);
        var km1 = bk.Movie("Kind Movie", inRadarr: true, gb: 40);
        bk.WatchAll("u1", ks1, 30);
        bk.WatchMovie("u1", km1, true, 30);
        var envk = await Env.StartAsync(bk.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.DryRun, MaxDeleteGbPerRun = 10 });
        var onlyMovies = await envk.Engine.CleanupAsync(false, true, default, CleanupScope.Movies);
        Expect(onlyMovies.ErrorMsg?.Code == "error.refusedMovies" && bk.World.Log.Count == 0, "Movies in Dry run: deleting movies only is refused, even though shows are in Delete");
        var mixed = await envk.Engine.CleanupAsync(false, true, default);
        var mixedMovie = mixed.Actions.Single(a => a.Kind == "Movie");
        Expect(mixed.Actions.Single(a => a.Title == "Kind Show").Action == "Deleted" && !bk.World.EpisodeFiles.Any(f => f.SeriesId == ks1.SonarrId), "Mixed run: the show (Delete) is removed");
        Expect(mixedMovie.Action == "WouldDelete" && bk.World.RadarrMovies[km1.RadarrId!.Value]["movieFile"] != null && !bk.World.Log.Any(l => l.Contains("movie", StringComparison.Ordinal)), "Mixed run: the movie (Dry run) is only listed, Radarr untouched");
        Expect(mixed.TotalBytes == 6 * GB, "Mixed run: the total counts only what was really removed (the 40 GB movie preview doesn't use up the 10 GB limit)");
        var schedShows = ClearrEngine.ScheduledDryRun(envk.Settings.Get().ShowsMode);
        var schedMovies = ClearrEngine.ScheduledDryRun(envk.Settings.Get().MoviesMode);
        Expect(schedShows == false && schedMovies == true, "Scheduled runs: shows delete, movies only preview");
        await envk.StopAsync();

        // Unmonitor fails: nothing of that item is deleted, and the failure is recorded.
        var b2 = new WorldBuilder(seed: 2);
        b2.User("u1", "Anna");
        var f1 = b2.Show("Fails To Unmonitor", "Ended", new[] { 2 }, inSonarr: true, gbPerFile: 1);
        var f2 = b2.Show("Fails Halfway", "Ended", new[] { 3 }, inSonarr: true, gbPerFile: 1);
        var fm = b2.Movie("Movie Fails To Unmonitor", inRadarr: true, gb: 2);
        b2.WatchAll("u1", f1, 30);
        b2.WatchAll("u1", f2, 30);
        b2.WatchMovie("u1", fm, true, 30);
        b2.World.FailSeriesPut.Add(f1.SonarrId!.Value);
        b2.World.FailMoviePut.Add(fm.RadarrId!.Value);
        var halfwayFiles = b2.World.EpisodeFiles.Where(f => f.SeriesId == f2.SonarrId).Select(f => f.Id).ToList();
        b2.World.FailEpisodeFileDelete.Add(halfwayFiles[1]);
        var env2 = await Env.StartAsync(b2.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete });
        var r2 = await env2.Engine.CleanupAsync(false, true, default);
        var a1 = r2.Actions.Single(a => a.Title == "Fails To Unmonitor");
        Expect(a1.Action == "Failed" && b2.World.EpisodeFiles.Count(f => f.SeriesId == f1.SonarrId) == 2, "Unmonitor fails in Sonarr: no files deleted, recorded as Failed");
        var am = r2.Actions.Single(a => a.Title.StartsWith("Movie Fails", StringComparison.Ordinal));
        Expect(am.Action == "Failed" && b2.World.RadarrMovies[fm.RadarrId.Value]["movieFile"] != null, "Unmonitor fails in Radarr: movie file kept, recorded as Failed");
        var a2 = r2.Actions.Single(a => a.Title == "Fails Halfway");
        Expect(a2.Action == "Failed" && a2.Detail.Contains("after deleting 1 of 3"), "Delete fails halfway: reported with how far it got (" + a2.Detail + ")");
        Expect(env2.History.GetAll().Count(h => h.Action == "Failed") == 3, "Failures are written to History");

        // Every kind of keep holds in Delete mode.
        var b3 = new WorldBuilder(seed: 3);
        b3.User("u1", "Anna");
        var k1 = b3.Show("Kept In Clearr", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var k2 = b3.Show("Kept By Jellyfin Tag", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1, jellyfinTags: new[] { "KEEP" });
        var k3 = b3.Show("Kept By Sonarr Tag", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1, sonarrTags: new[] { "keep" });
        var k4 = b3.Show("Season Kept", "Ended", new[] { 1, 1 }, inSonarr: true, gbPerFile: 1);
        var km = b3.Movie("Movie Kept In Clearr", inRadarr: true, gb: 1);
        foreach (var s in new[] { k1, k2, k3, k4 })
        {
            b3.WatchAll("u1", s, 30);
        }

        b3.WatchMovie("u1", km, true, 30);
        var env3 = await Env.StartAsync(b3.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete });
        env3.Keep.Set(k1.Id, true);
        env3.Keep.Set(k4.Seasons[1].Id, true);
        env3.Keep.Set(km.Id, true);
        var r3 = await env3.Engine.CleanupAsync(false, true, default);
        Expect(b3.World.EpisodeFiles.Count(f => f.SeriesId == k1.SonarrId || f.SeriesId == k2.SonarrId || f.SeriesId == k3.SonarrId) == 3, "Keep in Clearr, Jellyfin tag (any case) and Sonarr tag all protect a show");
        Expect(b3.World.EpisodeFiles.Any(f => f.SeriesId == k4.SonarrId && f.Season == 2) && !b3.World.EpisodeFiles.Any(f => f.SeriesId == k4.SonarrId && f.Season == 1), "Kept season stays; the show's other season is removed");
        Expect(b3.World.RadarrMovies[km.RadarrId!.Value]["movieFile"] != null, "Keep in Clearr protects a movie");

        // Favourites: kept while the option is on, but only favourites of tracked (not ignored) users count.
        var bf = new WorldBuilder(seed: 6);
        bf.User("u1", "Anna");
        bf.User("u2", "Guest");
        var fav1 = bf.Show("Anna's Favourite", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var fav2 = bf.Show("Favourite Season", "Ended", new[] { 1, 1 }, inSonarr: true, gbPerFile: 1);
        var fav3 = bf.Show("Ignored Guest's Favourite", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var favM = bf.Movie("Favourite Movie", inRadarr: true, gb: 1);
        foreach (var s in new[] { fav1, fav2, fav3 })
        {
            bf.WatchAll("u1", s, 30);
        }

        bf.WatchMovie("u1", favM, true, 30);
        bf.World.Favorites.Add(("u1", fav1.Id));
        bf.World.Favorites.Add(("u1", fav2.Seasons[0].Id));
        bf.World.Favorites.Add(("u2", fav3.Id));
        bf.World.Favorites.Add(("u1", favM.Id));
        var envf = await Env.StartAsync(bf.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, ExcludedUserIds = new() { "u2" } });
        var (_, favReport, _, _) = await envf.Engine.BuildAsync(default);
        Expect(favReport.Shows.Single(x => x.Name == "Anna's Favourite").KeptBy == "Favourite" && favReport.Movies.Single().KeptBy == "Favourite", "Favourite show and movie are kept (shown as kept by a favourite)");
        await envf.Engine.CleanupAsync(false, true, default);
        Expect(bf.World.EpisodeFiles.Count(f => f.SeriesId == fav1.SonarrId) == 1 && bf.World.RadarrMovies[favM.RadarrId!.Value]["movieFile"] != null, "Favourites survive a real cleanup");
        Expect(bf.World.EpisodeFiles.Any(f => f.SeriesId == fav2.SonarrId && f.Season == 1) && !bf.World.EpisodeFiles.Any(f => f.SeriesId == fav2.SonarrId && f.Season == 2), "A favourite season stays; the show's other season goes");
        Expect(!bf.World.EpisodeFiles.Any(f => f.SeriesId == fav3.SonarrId), "An ignored user's favourite doesn't hold anything back");
        var favOff = envf.Settings.Get();
        favOff.KeepFavorites = false;
        envf.Settings.Save(favOff);
        await envf.Engine.CleanupAsync(false, true, default);
        Expect(!bf.World.EpisodeFiles.Any(f => f.SeriesId == fav1.SonarrId), "With the option off, favourites are cleaned up like anything else");
        await envf.StopAsync();

        // Root folders left out: everything in them is kept, wherever the trailing slash is.
        var br = new WorldBuilder(seed: 7);
        br.User("u1", "Anna");
        var kids = br.Show("Kids Show", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1, root: "/media/kids/");
        var adult = br.Show("Adult Show", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1, root: "/media/tv/");
        var kidsMovie = br.Movie("Kids Movie", inRadarr: true, gb: 1, root: "/media/kids-movies");
        br.WatchAll("u1", kids, 30);
        br.WatchAll("u1", adult, 30);
        br.WatchMovie("u1", kidsMovie, true, 30);
        var envr = await Env.StartAsync(br.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, ExcludedRootFolders = new() { "/Media/Kids", "/media/kids-movies/" } });
        var (_, rootReport, _, _) = await envr.Engine.BuildAsync(default);
        Expect(rootReport.Shows.Single(x => x.Name == "Kids Show").KeptBy == "Root folder" && rootReport.Movies.Single().KeptBy == "Root folder" && rootReport.Shows.Single(x => x.Name == "Adult Show").Eligible, "Items in a left-out root folder are kept; others aren't");
        await envr.Engine.CleanupAsync(false, true, default);
        Expect(br.World.EpisodeFiles.Any(f => f.SeriesId == kids.SonarrId) && br.World.RadarrMovies[kidsMovie.RadarrId!.Value]["movieFile"] != null && !br.World.EpisodeFiles.Any(f => f.SeriesId == adult.SonarrId), "A real cleanup leaves left-out root folders alone");
        // Let go: one exception from a kept root folder, after which it's handled like anything else.
        RootFolders.SetException(envr.Settings, kidsMovie.Id, true);
        var (_, letGoReport, _, _) = await envr.Engine.BuildAsync(default);
        Expect(letGoReport.Movies.Single() is { Kept: false, LetGo: true, Eligible: true } && letGoReport.Shows.Single(x => x.Name == "Kids Show").KeptBy == "Root folder", "Let go: one item is no longer kept by its root folder; the rest still are");
        var envrSaved = envr.Settings.Get();
        envr.Settings.Save(envrSaved); // saving Settings keeps the exception
        Expect(envr.Settings.Get().RootFolderExceptions.SequenceEqual(new[] { kidsMovie.Id }), "Let go: the exception survives a settings save");
        Expect(envr.Settings.Get().ConfirmLetGo, "Let go asks for confirmation by default");
        RootFolders.SetException(envr.Settings, kidsMovie.Id, true, stopAsking: true);
        Expect(!envr.Settings.Get().ConfirmLetGo, "\"Never ask again\" in the Let go dialog turns the confirmation off");
        RootFolders.SetException(envr.Settings, kidsMovie.Id, false);
        (_, letGoReport, _, _) = await envr.Engine.BuildAsync(default);
        Expect(letGoReport.Movies.Single() is { Kept: true, KeptBy: "Root folder", LetGo: false }, "Let go: undo puts it back under its root folder");

        await envr.Engine.SetKeepAsync(kidsMovie.Id, "movie", true, default);
        var noRoot = envr.Settings.Get();
        noRoot.ExcludedRootFolders = new();
        envr.Settings.Save(noRoot);
        var (_, afterUntick, _, _) = await envr.Engine.BuildAsync(default);
        Expect(afterUntick.Movies.Single().KeptBy == "Clearr" && afterUntick.Shows.Single(x => x.Name == "Kids Show").Eligible, "A Keep added while the root folder is kept stays when the folder is unticked");
        var (sonarrRoots, radarrRoots) = await envr.Engine.RootFoldersAsync(default);
        Expect(sonarrRoots.Contains("/media/kids/") && sonarrRoots.Contains("/media/tv/") && radarrRoots.SequenceEqual(new[] { "/media/kids-movies" }), "Root folders listed from Sonarr and Radarr");
        await envr.StopAsync();

        // Free-space target: only drives below it are cleaned, oldest-finished first, stopping once above it.
        var bd = new WorldBuilder(seed: 8);
        bd.User("u1", "Anna");
        var old = bd.Show("Finished Long Ago", "Ended", new[] { 2 }, inSonarr: true, gbPerFile: 5, root: "/data/tv/");
        var mid = bd.Show("Finished Last Month", "Ended", new[] { 2 }, inSonarr: true, gbPerFile: 5, root: "/data/tv/");
        var recent = bd.Show("Finished Last Week", "Ended", new[] { 2 }, inSonarr: true, gbPerFile: 5, root: "/data/tv/");
        var roomy = bd.Movie("On The Roomy Drive", inRadarr: true, gb: 10, root: "/big/movies");
        bd.WatchAll("u1", old, 90);
        bd.WatchAll("u1", recent, 10);
        bd.WatchAll("u1", mid, 30);
        bd.WatchMovie("u1", roomy, true, 60);
        bd.World.Disks.Clear();
        bd.World.Disks.Add(("/data", 92L * GB)); // 8 GB short of 100
        bd.World.Disks.Add(("/big", 400L * GB));
        var envd = await Env.StartAsync(bd.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, FreeSpaceTargetGb = 100, MaxDeleteGbPerRun = 0 });
        var spacePreview = await envd.Engine.CleanupAsync(true, false, default);
        Expect(spacePreview.Actions.Where(a => a.Action == "WouldDelete").Select(a => a.Title).SequenceEqual(new[] { "Finished Long Ago" }), "Free-space target: the preview removes just enough, oldest-finished first");
        var spaceRun = await envd.Engine.CleanupAsync(false, true, default);
        Expect(!bd.World.EpisodeFiles.Any(f => f.SeriesId == old.SonarrId) && bd.World.EpisodeFiles.Any(f => f.SeriesId == mid.SonarrId) && bd.World.EpisodeFiles.Any(f => f.SeriesId == recent.SonarrId), "Free-space target: stops once the drive is above it");
        Expect(bd.World.RadarrMovies[roomy.RadarrId!.Value]["movieFile"] != null && spaceRun.Actions.Single(a => a.Title.StartsWith("On The Roomy Drive")).Parts.Any(p => p.Code == "outcome.enoughSpace"), "Free-space target: a drive with enough space is left alone");
        bd.World.Disks.Clear();
        var noDisks = await envd.Engine.CleanupAsync(true, false, default);
        Expect(noDisks.Actions.All(a => a.Action == "Skipped") && noDisks.Actions.Any(a => a.Parts.Any(p => p.Code == "outcome.driveUnknown")), "Free-space target: when the drive's space is unknown, nothing is removed");
        await envd.StopAsync();

        // Seerr: whole shows and movies are removed there too; seasons aren't; a Seerr problem doesn't undo anything.
        var bs = new WorldBuilder(seed: 9);
        bs.User("u1", "Anna");
        var sShow = bs.Show("Requested Show", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var sSeasons = bs.Show("Continuing Request", "Continuing", new[] { 1, 1 }, inSonarr: true, gbPerFile: 1);
        var sMovie = bs.Movie("Requested Movie", inRadarr: true, gb: 1);
        var sOther = bs.Movie("Not Requested", inRadarr: true, gb: 1);
        bs.WatchAll("u1", sShow, 30);
        bs.Watch("u1", sSeasons.Episodes.Where(x => x.Season == 1), 30);
        bs.WatchMovie("u1", sMovie, true, 30);
        bs.WatchMovie("u1", sOther, true, 30);
        var showTmdb = bs.World.Shows.Single(x => x.Id == sShow.Id).Tvdb + 70000;
        var contTmdb = bs.World.Shows.Single(x => x.Id == sSeasons.Id).Tvdb + 70000;
        bs.World.SeerrMedia[("tv", showTmdb)] = 11;
        bs.World.SeerrMedia[("tv", contTmdb)] = 12;
        bs.World.SeerrMedia[("movie", bs.World.Movies.Single(x => x.Id == sMovie.Id).Tmdb)] = 13;
        var envs = await Env.StartAsync(bs.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete });
        var withSeerr = envs.Settings.Get();
        withSeerr.Seerr = new ConnectionSettings { Url = envs.Url + "/seerr", ApiKey = "seerr-key" };
        envs.Settings.Save(withSeerr);
        var seerrRun = await envs.Engine.CleanupAsync(false, true, default);
        Expect(bs.World.SeerrDeleted.OrderBy(x => x).SequenceEqual(new[] { 11, 13 }), "Seerr: the removed show and movie are removed there too; a show with only a season removed isn't");
        Expect(seerrRun.Actions.Single(a => a.Title == "Requested Show").Parts.Any(p => p.Code == "outcome.seerrRemoved") && seerrRun.Actions.Single(a => a.Title.StartsWith("Not Requested")).Parts.Any(p => p.Code == "outcome.seerrNotFound"), "Seerr: History says what happened there");
        var badKey = envs.Settings.Get();
        badKey.Seerr.ApiKey = "wrong";
        envs.Settings.Save(badKey);
        Expect((await new Clearr.Clients.SeerrClient(new HttpClient(), badKey.Seerr).TestAsync(default).ContinueWith(t => t.IsFaulted)), "Seerr: Test fails with a wrong API key");
        await envs.StopAsync();

        // Seerr requesters: shown on what they asked for; with "Wait for the requester", nothing goes before they've finished it.
        var bq = new WorldBuilder(seed: 14);
        bq.User("u1", "Anna");
        bq.User("u2", "Bjorn");
        var asked = bq.Show("Asked For", "Ended", new[] { 1, 1, 1 }, inSonarr: true, gbPerFile: 1);
        var askedMovie = bq.Movie("Asked For Movie", inRadarr: true, gb: 1);
        var byName = bq.Movie("Requested By Name", inRadarr: true, gb: 1);
        bq.WatchAll("u1", asked, 30);
        bq.Watch("u2", asked.Episodes.Where(e => e.Season == 1), 30);
        bq.WatchMovie("u1", askedMovie, true, 30);
        bq.WatchMovie("u1", byName, true, 30);
        bq.WatchMovie("u2", byName, true, 30);
        var askedTvdb = bq.World.Shows.Single(x => x.Id == asked.Id).Tvdb;
        bq.World.SeerrRequests.Add(("tv", askedTvdb + 70000, askedTvdb, new[] { 1, 3 }, "u2", "Bjorn", 2));
        bq.World.SeerrRequests.Add(("movie", bq.World.Movies.Single(x => x.Id == askedMovie.Id).Tmdb, null, Array.Empty<int>(), "u2", "Bjorn", 5));
        bq.World.SeerrRequests.Add(("movie", bq.World.Movies.Single(x => x.Id == byName.Id).Tmdb, null, Array.Empty<int>(), null, "bjorn", 5));
        bq.World.SeerrRequests.Add(("movie", bq.World.Movies.Single(x => x.Id == askedMovie.Id).Tmdb, null, Array.Empty<int>(), null, "Stranger", 3));
        var envq = await Env.StartAsync(bq.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, DeleteShows = false });
        var (_, qr, _, _) = await envq.Engine.BuildAsync(default);
        var qs = qr.Shows.Single();
        Expect(qs.RequestedBy.Select(x => x.Name).SequenceEqual(new[] { "Bjorn" }) && qs.Seasons[0].RequestedBy.Single().Finished && qs.Seasons[1].RequestedBy.Count == 0 && qs.Seasons[2].RequestedBy.Single() is { Finished: false }, "Seerr requesters: per show and per requested season, with whether they've finished it");
        Expect(qr.Movies.Single(m => m.Name == "Requested By Name").RequestedBy.Single() is { Name: "Bjorn", Finished: true } && qr.Movies.Single(m => m.Name == "Asked For Movie").RequestedBy.Count == 1, "Seerr requesters: matched by name when there's no Jellyfin id; declined requests left out");
        Expect(qs.Seasons[2].Eligible && qr.Movies.Single(m => m.Name == "Asked For Movie").Eligible, "Seerr requesters: without the option, a requester who hasn't started doesn't hold anything back");
        var wait = envq.Settings.Get();
        wait.WaitForRequester = true;
        envq.Settings.Save(wait);
        (_, qr, _, _) = await envq.Engine.BuildAsync(default);
        qs = qr.Shows.Single();
        Expect(qs.Seasons[0].Eligible && qs.Seasons[1].Eligible && !qs.Seasons[2].Eligible && qs.Seasons[2].ReasonMsg!.ToString().Contains("Bjorn") && !qr.Movies.Single(m => m.Name == "Asked For Movie").Eligible && qr.Movies.Single(m => m.Name == "Requested By Name").Eligible, "Wait for the requester: only what the requester hasn't finished waits");
        var qrun = await envq.Engine.CleanupAsync(false, true, default);
        Expect(bq.World.EpisodeFiles.Any(f => f.SeriesId == asked.SonarrId && f.Season == 3) && !bq.World.EpisodeFiles.Any(f => f.SeriesId == asked.SonarrId && f.Season == 1) && bq.World.RadarrMovies[askedMovie.RadarrId!.Value]["movieFile"] != null, "Wait for the requester: a real cleanup keeps what the requester hasn't watched");
        Expect(qrun.Actions.Single(a => a.Title.StartsWith("Requested By Name")).Detail.Contains("requested by Bjorn"), "Seerr requesters: History says who requested it");
        await envq.StopAsync();

        // Several Keep tags: any of them keeps an item; Clearr's Keep button uses the first.
        var bt = new WorldBuilder(seed: 12);
        bt.User("u1", "Anna");
        var uhd = bt.Show("UHD Show", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1, sonarrTags: new[] { "4K" });
        var plain = bt.Show("Plain Show", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var uhdMovie = bt.Movie("UHD Movie", inRadarr: true, gb: 1, jellyfinTags: new[] { "4k" });
        bt.WatchAll("u1", uhd, 30);
        bt.WatchAll("u1", plain, 30);
        bt.WatchMovie("u1", uhdMovie, true, 30);
        var envt = await Env.StartAsync(bt.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, KeepTag = "keep, 4k ,,  " });
        Expect(envt.Settings.Get().KeepTags().SequenceEqual(new[] { "keep", "4k" }), "Keep tags: split on commas, trimmed, empty ones dropped");
        var (_, tagReport, _, _) = await envt.Engine.BuildAsync(default);
        Expect(tagReport.Shows.Single(x => x.Name == "UHD Show").KeptBy == "Sonarr tag 4K" && tagReport.Movies.Single().KeptBy == "Jellyfin tag", "Keep tags: a Sonarr or Jellyfin tag matching any of them keeps the item");
        await envt.Engine.SetKeepAsync(plain.Id, "show", true, default);
        var (sTags, rTags) = await envt.Engine.TagsAsync(default);
        Expect(sTags.Contains("4K") && sTags.Contains("keep") && rTags.Count == 0, "Tag suggestions: Sonarr's and Radarr's tags are listed");
        Expect(bt.World.SonarrTags.ContainsValue("keep") && !bt.World.SonarrTags.ContainsValue("keep, 4k"), "Keep tags: the Keep button tags Sonarr with the first one");
        await envt.Engine.CleanupAsync(false, true, default);
        Expect(bt.World.EpisodeFiles.Any(f => f.SeriesId == uhd.SonarrId) && bt.World.RadarrMovies[uhdMovie.RadarrId!.Value]["movieFile"] != null, "Keep tags: a real cleanup leaves 4k-tagged items alone");
        await envt.StopAsync();

        // Daily shows: watched episodes go one by one; the show and its seasons stay monitored.
        var bdy = new WorldBuilder(seed: 11);
        bdy.User("u1", "Anna");
        bdy.User("u2", "Bjorn");
        var news = bdy.Show("Evening News", "Continuing", new[] { 4 }, inSonarr: true, gbPerFile: 1, sonarrTags: new[] { "daily" });
        bdy.Watch("u1", news.Episodes.Where(e => e.Number <= 2), 30);
        bdy.Watch("u2", news.Episodes.Where(e => e.Number == 1), 30);
        bdy.Partial("u2", news.Episodes.Single(e => e.Number == 2), 0);
        bdy.Watch("u1", news.Episodes.Where(e => e.Number == 4), 1);
        var envy = await Env.StartAsync(bdy.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, DailyTag = "Daily", GraceDays = 7 });
        var (_, dailyReport, _, _) = await envy.Engine.BuildAsync(default);
        var dr = dailyReport.Shows.Single();
        Expect(dr.Daily && !dr.Eligible && dr.Seasons.All(x => !x.Eligible) && dr.ReadyEpisodes.Select(x => x.Number).SequenceEqual(new[] { 1 }), "Daily show: only the episode everyone who started has finished (and whose grace is over) is ready");
        await envy.Engine.CleanupAsync(false, true, default);
        var newsFiles = bdy.World.EpisodeFiles.Where(f => f.SeriesId == news.SonarrId).Select(f => bdy.World.FileEpisode[f.Id]).OrderBy(x => x).ToList();
        Expect(newsFiles.SequenceEqual(new[] { 2, 3, 4 }) && !bdy.World.Log.Any(l => l.StartsWith("PUT series", StringComparison.Ordinal)) && bdy.World.Log.Any(l => l.StartsWith("PUT episodemonitor", StringComparison.Ordinal)), "Daily show: episode 1's file is deleted and only that episode unmonitored; the series stays monitored");
        await envy.StopAsync();

        // Leaving soon: what waits for its grace period (or the size limit) is in the collection; removed and kept items aren't.
        var bl = new WorldBuilder(seed: 10);
        bl.User("u1", "Anna");
        var gone = bl.Show("Finished Long Ago", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var soon = bl.Show("Finished Yesterday", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var keptSoon = bl.Show("Kept But Finished", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1, sonarrTags: new[] { "keep" });
        var half = bl.Show("Half Watched", "Ended", new[] { 2 }, inSonarr: true, gbPerFile: 1);
        var soonMovie = bl.Movie("Movie Finished Yesterday", inRadarr: true, gb: 1);
        bl.WatchAll("u1", gone, 30);
        bl.WatchAll("u1", soon, 1);
        bl.WatchAll("u1", keptSoon, 1);
        bl.Watch("u1", half.Episodes.Take(1), 1);
        bl.WatchMovie("u1", soonMovie, true, 1);
        var envl = await Env.StartAsync(bl.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, GraceDays = 7, LeavingSoonCollection = true });
        bl.World.Collections["old"] = ("Leaving soon", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { half.Id });
        await envl.Engine.CleanupAsync(false, true, default);
        var leaving = bl.World.Collections["old"].Items;
        Expect(leaving.SetEquals(new[] { soon.Id, soonMovie.Id }) && bl.World.Collections.Count == 1, "Leaving soon: the collection holds what waits for its grace period; removed, kept and unfinished items are taken out");
        // The same list on the Shows and Movies pages: what waits for its grace period, with the day it ends.
        var builtL = await envl.Engine.BuildAsync(default);
        await envl.Engine.AddLeavingAsync(builtL, default);
        var listed = builtL.Report.Leaving;
        Expect(builtL.Report.GraceDays == 7 && listed.Select(x => x.Id).ToHashSet().SetEquals(new[] { soon.Id, soonMovie.Id })
            && listed.All(x => DateTime.TryParse(x.Until, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var until)
                && until.Date > DateTime.UtcNow.Date.AddDays(4) && until.Date <= DateTime.UtcNow.Date.AddDays(7) && x.Reason?.Code == "reason.grace"),
            "Leaving soon section: lists what waits for its grace period with the day it ends (kept, unfinished and removed items aren't listed)");
        var leaveOff = envl.Settings.Get();
        leaveOff.MoviesMode = CleanupMode.DryRun;
        envl.Settings.Save(leaveOff);
        await envl.Engine.CleanupAsync(true, true, default);
        Expect(bl.World.Collections["old"].Items.Contains(soon.Id) && !bl.World.Collections["old"].Items.Contains(soonMovie.Id), "Leaving soon: kinds not in Delete mode aren't listed (nothing is leaving)");
        await envl.StopAsync();

        // Leaving soon with a free-space target: only what's on a drive that's short of space is leaving.
        var blf = new WorldBuilder(seed: 15);
        blf.User("u1", "Anna");
        var shortShow = blf.Show("On The Full Drive", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1, root: "/data/tv/");
        var roomyMovie = blf.Movie("On The Roomy Drive", inRadarr: true, gb: 1, root: "/big/movies");
        var unknownMovie = blf.Movie("On An Unknown Drive", inRadarr: true, gb: 1, root: "/elsewhere/movies");
        blf.WatchAll("u1", shortShow, 1);
        blf.WatchMovie("u1", roomyMovie, true, 1);
        blf.WatchMovie("u1", unknownMovie, true, 1);
        blf.World.Disks.Clear();
        blf.World.Disks.Add(("/data", 92L * GB));
        blf.World.Disks.Add(("/big", 400L * GB));
        var envlf = await Env.StartAsync(blf.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, GraceDays = 7, FreeSpaceTargetGb = 100, LeavingSoonCollection = true });
        await envlf.Engine.CleanupAsync(false, true, default);
        Expect(blf.World.Collections.Values.Single().Items.SetEquals(new[] { shortShow.Id }), "Leaving soon with a free-space target: only items on a drive short of space are listed");
        var builtF = await envlf.Engine.BuildAsync(default);
        await envlf.Engine.AddLeavingAsync(builtF, default);
        Expect(builtF.Report.Leaving.Select(x => x.Id).SequenceEqual(new[] { shortShow.Id }), "Leaving soon section with a free-space target: only items on a drive short of space are listed");
        blf.World.Disks[0] = ("/data", 300L * GB);
        await envlf.Engine.CleanupAsync(false, true, default);
        Expect(blf.World.Collections.Values.Single().Items.Count == 0, "Leaving soon with a free-space target: once the drive has room again, the collection empties");
        await envlf.StopAsync();

        // A Jellyfin that won't put seasons in a collection: the season's show is listed instead.
        var bls = new WorldBuilder(seed: 13);
        bls.User("u1", "Anna");
        var halfway = bls.Show("Season One Done", "Continuing", new[] { 1, 1 }, inSonarr: true, gbPerFile: 1);
        bls.Watch("u1", halfway.Episodes.Where(e => e.Season == 1), 1);
        bls.World.CollectionsRefuseSeasons = true;
        var envls = await Env.StartAsync(bls.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, GraceDays = 7, LeavingSoonCollection = true });
        envls.Engine.Problems = new ProblemStore(new ConfigPaths(Path.Combine(Path.GetTempPath(), "clearr-p-" + Guid.NewGuid().ToString("N")[..8])));
        await envls.Engine.CleanupAsync(false, true, default);
        var only = bls.World.Collections.Values.Single().Items;
        await envls.Engine.CleanupAsync(false, true, default);
        Expect(only.SetEquals(new[] { halfway.Id }) && bls.World.Collections.Values.Single().Items.SetEquals(new[] { halfway.Id }) && envls.Engine.Problems.All().Count == 0, "Leaving soon: when Jellyfin won't take a season, its show is listed instead (and stays listed)");
        await envls.StopAsync();

        // Grace period, someone still watching, someone who never started.
        var b4 = new WorldBuilder(seed: 4);
        b4.User("u1", "Anna");
        b4.User("u2", "Bjorn");
        b4.User("u3", "Cleo");
        var g1 = b4.Show("Finished Yesterday", "Ended", new[] { 2 }, inSonarr: true, gbPerFile: 1);
        var g2 = b4.Show("Bjorn Still Watching", "Ended", new[] { 3 }, inSonarr: true, gbPerFile: 1);
        b4.WatchAll("u1", g1, 1);
        b4.WatchAll("u1", g2, 30);
        b4.Watch("u2", g2.Episodes.Take(1), 1);
        var env4 = await Env.StartAsync(b4.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete, GraceDays = 7 });
        var r4 = await env4.Engine.CleanupAsync(false, true, default);
        Expect(b4.World.Log.Count == 0 && r4.Actions.Count == 0, "Grace period and an active viewer both block deletion (Cleo never started and doesn't matter)");
        await env4.StopAsync();

        // Plugin with the Jellyfin fallback: what Sonarr/Radarr manage still goes through them; only the rest goes through Jellyfin.
        var bj = new WorldBuilder(seed: 16);
        bj.User("u1", "Anna");
        var viaSonarr = bj.Show("Through Sonarr", "Ended", new[] { 1 }, inSonarr: true, gbPerFile: 1);
        var onlyJf = bj.Show("Only In Jellyfin", "Ended", new[] { 1 }, inSonarr: false, gbPerFile: 1);
        var viaRadarr = bj.Movie("Through Radarr", inRadarr: true, gb: 1);
        var onlyJfMovie = bj.Movie("Movie Only In Jellyfin", inRadarr: false, gb: 1);
        bj.WatchAll("u1", viaSonarr, 30);
        bj.WatchAll("u1", onlyJf, 30);
        bj.WatchMovie("u1", viaRadarr, true, 30);
        bj.WatchMovie("u1", onlyJfMovie, true, 30);
        var envj = await Env.StartAsync(bj.World, new ClearrSettings { ShowsMode = CleanupMode.Delete, MoviesMode = CleanupMode.Delete });
        await envj.Engine.CleanupAsync(false, true, default);
        Expect(!bj.World.EpisodeFiles.Any(f => f.SeriesId == viaSonarr.SonarrId) && bj.World.RadarrMovies[viaRadarr.RadarrId!.Value]["movieFile"] == null, "App: what Sonarr/Radarr manage is removed through them");
        var appTouchedJf = envj.Deleter.Deleted.Count;
        await envj.DirectEngine.CleanupAsync(false, true, default);
        Expect(appTouchedJf == 0 && envj.Deleter.Deleted.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "Movie:" + onlyJfMovie.Id, "Show:" + onlyJf.Id }.OrderBy(x => x, StringComparer.Ordinal)), "Plugin fallback: only items Sonarr/Radarr don't manage are deleted through Jellyfin");
        await envj.StopAsync();
    }

    // ------------------------------------------------------------------ the rules, checked directly

    private static readonly DateTime At = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A hand-built library, for checking Analyzer's rules exactly (fixed clock, no fake servers).</summary>
    private sealed class Lib
    {
        private int _arrId;

        public Lib(params string[] names)
        {
            for (var i = 0; i < names.Length; i++)
            {
                Snap.Users.Add(new MediaUser("u" + (i + 1), names[i]));
            }
        }

        public LibrarySnapshot Snap { get; } = new() { SonarrConnected = true, RadarrConnected = true };

        public HashSet<string> Kept { get; } = new();

        /// <summary>A show in Sonarr with seasons 1, 2 … holding the given numbers of episodes.</summary>
        public ShowInfo Show(string name, string status, params int[] eps)
        {
            var show = new ShowInfo { Id = name, Name = name, Status = status, ArrId = ++_arrId };
            for (var n = 1; n <= eps.Length; n++)
            {
                show.Seasons.Add(Season(name, n, eps[n - 1], ""));
            }

            Snap.Shows.Add(show);
            return show;
        }

        public static SeasonInfo Season(string show, int? number, int eps, string name) => new()
        {
            Id = $"{show}/s{number}",
            Number = number,
            Name = name,
            Episodes = Enumerable.Range(1, eps).Select(e => new EpisodeInfo { Id = $"{show}/s{number}e{e}", Season = number, Number = e }).ToList(),
        };

        public MovieInfo Movie(string name)
        {
            var m = new MovieInfo { Id = name, Name = name, ArrId = ++_arrId };
            Snap.Movies.Add(m);
            return m;
        }

        public void Play(string user, string item, bool played, long ticks, DateTime? at)
        {
            if (!Snap.UserData.TryGetValue(item, out var byUser))
            {
                Snap.UserData[item] = byUser = new();
            }

            byUser[user] = new PlayState(played, ticks, at);
        }

        public void Watch(string user, IEnumerable<EpisodeInfo> eps, double daysAgo)
        {
            foreach (var e in eps)
            {
                Play(user, e.Id, true, 0, At.AddDays(-daysAgo));
            }
        }

        public void WatchAll(string user, ShowInfo show, double daysAgo) => Watch(user, show.Seasons.SelectMany(x => x.Episodes), daysAgo);

        public void Partial(string user, EpisodeInfo ep, double daysAgo) => Play(user, ep.Id, false, 6_000_000_000, At.AddDays(-daysAgo));

        public WatchReport Build(ClearrSettings s, bool direct = false) => Analyzer.Build(Snap, s, Kept.Contains, At, direct);
    }

    /// <summary>
    /// Analyzer's decisions checked one rule at a time. The randomized worlds only check that nothing deleted breaks the
    /// rules, so a rule that's broken towards keeping more, or a case they rarely build, goes unnoticed there.
    /// </summary>
    private static void AnalyzerRules(Action<bool, string> expect)
    {
        static bool Ready(ShowReport x) => x.Eligible && x.Seasons.All(y => y.Eligible);
        static bool Blocked(ShowReport x) => !x.Eligible && x.ReasonMsg?.Code == "reason.blocked" && x.Seasons.All(y => !y.Eligible && y.ReasonMsg?.Code == "reason.blocked");
        static UserProgress Of(ShowReport x, string uid) => x.Users.Single(u => u.UserId == uid);

        // The report itself.
        var meta = new Lib("Anna", "Bjorn");
        meta.Snap.Warnings.Add("Radarr didn't answer");
        foreach (var name in new[] { "beta", "Alpha", "gamma" })
        {
            meta.Movie(name);
        }

        var metaReport = meta.Build(new ClearrSettings { ExcludedUserIds = new() { "U2" }, AllowDirectDelete = true }, direct: true);
        expect(metaReport.GeneratedAt == At && metaReport.TrackedUsers.SequenceEqual(new[] { "Anna" }) && metaReport.SonarrConnected && metaReport.RadarrConnected && metaReport.DirectDelete && metaReport.Warnings.SequenceEqual(new[] { "Radarr didn't answer" }), "Report: time, tracked users (ignored ones left out), connections, warnings and the Jellyfin fallback");
        expect(metaReport.Movies.Select(m => m.Name).SequenceEqual(new[] { "Alpha", "beta", "gamma" }), "Report: movies in name order, ignoring case (the order a size-limited run works through them)");

        // Which seasons count, and which one is the newest.
        var sh = new Lib("Anna");
        var shapes = new ShowInfo { Id = "Shapes", Name = "Shapes", Status = "Continuing", ArrId = 90 };
        shapes.Seasons.AddRange(new[] { Lib.Season("Shapes", 2, 2, " "), Lib.Season("Shapes", null, 1, "Extras"), Lib.Season("Shapes", 0, 2, "Specials"), Lib.Season("Shapes", 1, 1, "Pilot Season"), Lib.Season("Shapes", 3, 0, "Season 3") });
        sh.Snap.Shows.Add(shapes);
        sh.Snap.Shows.Add(new ShowInfo { Id = "Empty", Name = "Empty", Status = "Ended", ArrId = 91, Seasons = { Lib.Season("Empty", 1, 0, "") } });
        sh.WatchAll("u1", shapes, 30);
        var shr = sh.Build(new ClearrSettings { GraceDays = 0 });
        var sr = shr.Shows.Single(x => x.Name == "Shapes");
        expect(shr.Shows.All(x => x.Name != "Empty"), "A show without episodes isn't listed");
        expect(sr.Seasons.Select(x => x.Number).SequenceEqual(new int?[] { 1, 2, null }) && sr.EpisodeCount == 4, "Seasons: specials left out (the option is off), empty seasons skipped, in number order with unnumbered ones last");
        expect(sr.Seasons.Select(x => x.Name).SequenceEqual(new[] { "Pilot Season", "Season 2", "Extras" }), "Seasons: Jellyfin's name, or \"Season N\" when it has none");
        expect(sr.Seasons[0].Eligible && !sr.Seasons[1].Eligible, "Continuing show: the newest season with episodes is protected, even when an empty next season is already listed");
        var sp = new Lib("Anna");
        var onlySpecials = new ShowInfo { Id = "Specials Only", Name = "Specials Only", Status = "Continuing", ArrId = 92, Seasons = { Lib.Season("Specials Only", 0, 2, "Specials") } };
        sp.Snap.Shows.Add(onlySpecials);
        sp.WatchAll("u1", onlySpecials, 30);
        expect(sp.Build(new ClearrSettings { GraceDays = 0, IncludeSpecials = true }).Shows.Single().Seasons.Single().Eligible, "Specials (when included) aren't \"the newest season\" of a continuing show");

        // How it would be removed: Sonarr/Radarr for what they manage, Jellyfin (plugin fallback) for the rest, or not at all.
        Lib Managed(bool connected)
        {
            var l = new Lib("Anna");
            l.Snap.SonarrConnected = l.Snap.RadarrConnected = connected;
            var shows = new[] { l.Show("Managed", "Ended", 1, 1), l.Show("Loose", "Ended", 1, 1) };
            var movies = new[] { l.Movie("Managed Movie"), l.Movie("Loose Movie") };
            shows[1].ArrId = null;
            movies[1].ArrId = null;
            if (!connected)
            {
                shows[0].ArrId = null; // nothing is matched to Sonarr/Radarr when they can't be reached
                movies[0].ArrId = null;
            }

            foreach (var x in shows)
            {
                l.WatchAll("u1", x, 30);
            }

            foreach (var m in movies)
            {
                l.Play("u1", m.Id, true, 0, At.AddDays(-30));
            }

            return l;
        }

        var app = new ClearrSettings { GraceDays = 0 };
        var plugin = new ClearrSettings { GraceDays = 0, AllowDirectDelete = true };
        var v = Managed(true).Build(app);
        expect(v.Shows.Single(x => x.Name == "Managed") is { Via: "Sonarr" } ms && Ready(ms) && v.Movies.Single(x => x.Name == "Managed Movie") is { Via: "Radarr", Eligible: true }, "Managed by Sonarr/Radarr: removed through them");
        expect(v.Shows.Single(x => x.Name == "Loose") is { Via: null } ls && Blocked(ls) && v.Movies.Single(x => x.Name == "Loose Movie") is { Via: null, Eligible: false } lm && lm.ReasonMsg?.Code == "reason.blocked", "App: something Sonarr/Radarr don't manage can't be removed and says so");
        v = Managed(true).Build(plugin, direct: true);
        expect(v.Shows.Single(x => x.Name == "Managed").Via == "Sonarr" && v.Shows.Single(x => x.Name == "Loose") is { Via: "Jellyfin" } pl && Ready(pl) && v.Movies.Single(x => x.Name == "Managed Movie").Via == "Radarr" && v.Movies.Single(x => x.Name == "Loose Movie") is { Via: "Jellyfin", Eligible: true }, "Plugin fallback: Sonarr/Radarr for what they manage, Jellyfin for the rest");
        v = Managed(false).Build(app);
        expect(v.Shows.All(x => x.Via == null && Blocked(x)) && v.Movies.All(m => m.Via == null && !m.Eligible && m.ReasonMsg?.Code == "reason.blocked"), "Sonarr/Radarr not connected: the app can't remove anything, and says so per show, season and movie");
        v = Managed(false).Build(plugin, direct: true);
        expect(v.Shows.All(x => x.Via == "Jellyfin" && Ready(x)) && v.Movies.All(m => m is { Via: "Jellyfin", Eligible: true }), "Sonarr/Radarr not connected, plugin fallback: removed through Jellyfin");

        // Keep labels: the UI lets Clearr's Keep button undo only its own tag ("Sonarr tag"), not another one.
        var kl = new Lib("Anna");
        kl.Show("Own Tag", "Ended", 1).ArrKeepTag = "Keep";
        kl.Show("Other Tag", "Ended", 1).ArrKeepTag = "4k";
        kl.Movie("Tagged Movie").ArrKeepTag = "keep";
        kl.Snap.Shows[0].ProviderIds["tvdb"] = "81189";
        var klr = kl.Build(new ClearrSettings { KeepTag = "keep, 4k" });
        expect(klr.Shows.Single(x => x.Name == "Own Tag").KeptBy == "Sonarr tag" && klr.Shows.Single(x => x.Name == "Other Tag").KeptBy == "Sonarr tag 4k" && klr.Movies.Single().KeptBy == "Radarr tag", "Keep labels: the first Keep tag shows as Clearr's own (\"Sonarr tag\", \"Radarr tag\"); others are named");
        expect(klr.Shows.Single(x => x.Name == "Own Tag").TvdbId == "81189" && klr.Shows.Single(x => x.Name == "Other Tag").TvdbId == null, "Report: a show's TVDB id when Jellyfin has one");

        // Let go marks only what's in a kept root folder and has the exception.
        var lg = new Lib("Anna");
        lg.Show("Let Go", "Ended", 1).ArrRootFolder = "/kids/";
        lg.Show("Still Kept", "Ended", 1).ArrRootFolder = "/kids";
        lg.Show("Elsewhere", "Ended", 1).ArrRootFolder = "/tv";
        var lgr = lg.Build(new ClearrSettings { ExcludedRootFolders = new() { "/kids" }, RootFolderExceptions = new() { "Let Go", "Elsewhere" } });
        expect(lgr.Shows.Single(x => x.Name == "Let Go") is { Kept: false, LetGo: true } && lgr.Shows.Single(x => x.Name == "Still Kept") is { Kept: true, LetGo: false, KeptBy: "Root folder" } && lgr.Shows.Single(x => x.Name == "Elsewhere") is { Kept: false, LetGo: false }, "Let go (shows): only an exception from a kept root folder is shown as let go");

        // Wait for the requester.
        var wait = new ClearrSettings { GraceDays = 0, WaitForRequester = true, AbandonedUsersBlockCleanup = false, InactiveDays = 30 };
        var rq = new Lib("Anna", "Bjorn");
        var twoAsks = rq.Show("Two Requests", "Ended", 1, 1);
        var askedOne = rq.Show("Asked For One", "Ended", 1, 1);
        var askedAll = rq.Show("Asked For All", "Ended", 1, 1);
        twoAsks.Requests.AddRange(new[] { new MediaRequest { UserId = "u2", Name = "Bjorn", Seasons = { 1 } }, new MediaRequest { UserId = "u2", Name = "Bjorn", Seasons = { 2 } } });
        askedOne.Requests.Add(new MediaRequest { UserId = "u2", Name = "Bjorn", Seasons = { 1 } });
        askedAll.Requests.Add(new MediaRequest { UserId = "u2", Name = "Bjorn" });
        foreach (var x in new[] { twoAsks, askedOne, askedAll })
        {
            rq.WatchAll("u1", x, 30);
        }

        rq.Watch("u2", askedOne.Seasons[0].Episodes, 60); // Bjorn finished the season he asked for, long ago
        rq.Watch("u2", askedAll.Seasons[0].Episodes, 60); // … but only half of the show he asked for
        var rqr = rq.Build(wait);
        expect(rqr.Shows.Single(x => x.Name == "Two Requests") is { Eligible: false } t2 && t2.ReasonMsg?.Code == "reason.blocked" && t2.RequestedBy.Single() is { Name: "Bjorn", Finished: false }, "Wait for the requester: separate requests for each season all have to be finished before the show goes");
        expect(rqr.Shows.Single(x => x.Name == "Asked For One") is { Eligible: true } a1 && a1.RequestedBy.Single().Finished, "Wait for the requester: having finished the seasons they asked for is enough");
        expect(rqr.Shows.Single(x => x.Name == "Asked For All") is { Eligible: false } aa && aa.ReasonMsg?.Code == "reason.blocked" && !aa.RequestedBy.Single().Finished && aa.Seasons[0].Eligible && !aa.Seasons[1].Eligible, "Wait for the requester: a whole-show request waits for every season, even when the requester stopped watching long ago");

        var rm = new Lib("Anna", "Bjorn", "Cleo");
        var others = rm.Movie("Asked By Others");
        var sameName = rm.Movie("Same Name");
        others.Requests.AddRange(new[] { new MediaRequest { UserId = "u2", Name = "Bjorn" }, new MediaRequest { Name = "Stranger" }, new MediaRequest { Name = "Guest" } });
        sameName.Requests.AddRange(new[] { new MediaRequest { UserId = "u1", Name = "Sam" }, new MediaRequest { UserId = "u3", Name = "Sam" } });
        rm.Play("u1", others.Id, true, 0, At.AddDays(-30));
        rm.Play("u1", sameName.Id, true, 0, At.AddDays(-30));
        var idLike = rm.Movie("Name Like An Id");
        idLike.Requests.AddRange(new[] { new MediaRequest { Name = "u3" }, new MediaRequest { UserId = "u3", Name = "Cleo" } });
        rm.Play("u1", idLike.Id, true, 0, At.AddDays(-30));
        var rmr = rm.Build(new ClearrSettings { GraceDays = 0, WaitForRequester = true, ExcludedUserIds = new() { "u2" } });
        var ob = rmr.Movies.Single(x => x.Name == "Asked By Others");
        expect(ob.Eligible && ob.RequestedBy.Count == 3 && ob.RequestedBy.Where(x => x.UserId == null).Select(x => x.Name).SequenceEqual(new[] { "Stranger", "Guest" }), "Wait for the requester: ignored and unmatched requesters don't hold anything back, and each unmatched one is listed");
        expect(rmr.Movies.Single(x => x.Name == "Same Name") is { Eligible: false } sn && sn.RequestedBy.Count == 2, "Wait for the requester: two people with the same name in Seerr are still two requesters");
        expect(rmr.Movies.Single(x => x.Name == "Name Like An Id") is { Eligible: false } il && il.RequestedBy.Count == 2 && il.ReasonMsg?.Code == "reason.blocked", "Wait for the requester: an unmatched requester whose name looks like a user id doesn't hide that user's request");

        // Daily shows: a kept season's episodes stay.
        var dl = new Lib("Anna");
        var news = dl.Show("News", "Continuing", 2, 2);
        news.ArrTags.Add("Daily");
        dl.WatchAll("u1", news, 30);
        dl.Kept.Add(news.Seasons[0].Id);
        expect(dl.Build(new ClearrSettings { GraceDays = 0, DailyTag = "daily" }).Shows.Single().ReadyEpisodes.Select(e => (e.Season, e.Number)).SequenceEqual(new[] { (2, 1), (2, 2) }), "Daily show: episodes of a kept season are never ready to go");
        var ut = new Lib("Anna");
        var unknownTag = ut.Show("Unknown Tag", "Continuing", 2, 2);
        unknownTag.ArrTags.Add(""); // a tag id Sonarr's tag list doesn't have comes through with no label
        ut.WatchAll("u1", unknownTag, 30);
        var utr = ut.Build(new ClearrSettings { GraceDays = 0, DailyTag = "" }).Shows.Single();
        expect(utr is { Daily: false, ReadyEpisodes.Count: 0 } && utr.Seasons[0].Eligible && !utr.Seasons[1].Eligible, "Daily shows off: a tag without a label doesn't make a show daily (its newest season stays protected)");

        // Who started, who's still watching, who dropped off.
        var p = new Lib("Anna", "Bjorn", "Cleo", "Dana");
        var untouched = p.Show("Untouched", "Ended", 2);
        var staleDate = p.Show("Stale Date", "Ended", 3);
        var going = p.Show("Still Going", "Ended", 3);
        var edge = p.Show("Edge", "Ended", 3);
        foreach (var x in new[] { untouched, staleDate, going, edge })
        {
            p.WatchAll("u1", x, 30);
        }

        foreach (var e in untouched.Seasons[0].Episodes)
        {
            p.Play("u2", e.Id, false, 0, null); // Jellyfin keeps a record for items nobody played
        }

        p.Watch("u2", staleDate.Seasons[0].Episodes.Take(1), 60);
        p.Play("u2", staleDate.Seasons[0].Episodes[1].Id, false, 0, At.AddDays(-1)); // marked unplayed yesterday
        p.Watch("u2", going.Seasons[0].Episodes.Take(1), 60);
        p.Watch("u2", going.Seasons[0].Episodes.Skip(1).Take(1), 1);
        p.Watch("u2", edge.Seasons[0].Episodes.Take(1), 30); // exactly InactiveDays ago
        p.Watch("u3", edge.Seasons[0].Episodes.Take(1), 29.5);
        var pr = p.Build(new ClearrSettings { GraceDays = 0, InactiveDays = 30, AbandonedUsersBlockCleanup = false });
        var unt = pr.Shows.Single(x => x.Name == "Untouched");
        expect(Ready(unt) && Of(unt, "u2").Status == WatchStatus.NotStarted, "A play record with no progress doesn't count as starting");
        var sd = Of(pr.Shows.Single(x => x.Name == "Stale Date"), "u2");
        expect(sd.LastActivity == At.AddDays(-60) && sd.LastEpisode == "S01E01" && sd.Flags.SequenceEqual(new[] { WatchFlag.Sampled }), "A last-played date on an episode that isn't watched or in progress isn't activity");
        var gr = pr.Shows.Single(x => x.Name == "Still Going");
        expect(Of(gr, "u2") is { Status: WatchStatus.InProgress, LastEpisode: "S01E02" } g2 && g2.LastActivity == At.AddDays(-1) && g2.Flags.Count == 0 && !gr.Eligible && gr.ReasonMsg?.Code == "reason.waiting", "The latest activity counts: someone who watched yesterday hasn't dropped off, and is waited for");
        var ed = pr.Shows.Single(x => x.Name == "Edge");
        expect(Of(ed, "u2").IsAbandoned && !Of(ed, "u3").IsAbandoned, "Dropped off: exactly InactiveDays without watching counts; a little less doesn't");
        var zero = new Lib("Anna");
        var z = zero.Show("Zero", "Ended", 3);
        zero.Watch("u1", z.Seasons[0].Episodes.Take(1), 0.5);
        expect(Of(zero.Build(new ClearrSettings { InactiveDays = 0 }).Shows.Single(), "u1").Flags.Count == 0, "Dropped off: InactiveDays 0 is treated as 1 day");

        var ab = new Lib("Anna", "Bjorn");
        var dropped = ab.Show("Dropped", "Ended", 3);
        ab.WatchAll("u1", dropped, 30);
        ab.Watch("u2", dropped.Seasons[0].Episodes.Take(1), 60);
        expect(Ready(ab.Build(new ClearrSettings { GraceDays = 0, AbandonedUsersBlockCleanup = false }).Shows.Single()), "Dropped-off viewers don't hold anything back when that option is off");
        expect(ab.Build(new ClearrSettings { GraceDays = 0, AbandonedUsersBlockCleanup = true }).Shows.Single() is { Eligible: false } dr && dr.ReasonMsg?.Code == "reason.waiting", "Dropped-off viewers hold it back when that option is on");

        // Flags shown on a viewer who dropped off.
        var fl = new Lib("Anna", "Bjorn", "Cleo", "Dana");
        var six = fl.Show("Six", "Ended", 6);
        var eps = six.Seasons[0].Episodes;
        fl.Watch("u1", eps.Take(3), 60);
        fl.Watch("u2", eps.Take(4), 60);
        var three = fl.Show("Three", "Ended", 3);
        var e3 = three.Seasons[0].Episodes;
        fl.Watch("u1", e3.Take(1), 60);
        fl.Partial("u1", e3[1], 59);
        fl.Partial("u2", e3[0], 60);
        fl.Watch("u2", e3.Skip(1).Take(1), 59);
        fl.Play("u3", e3[0].Id, true, 0, null);
        fl.Play("u3", e3[1].Id, true, 0, null);
        var flr = fl.Build(new ClearrSettings { SampledMaxEpisodes = 3, InactiveDays = 30 });
        var sixR = flr.Shows.Single(x => x.Name == "Six");
        var threeR = flr.Shows.Single(x => x.Name == "Three");
        expect(Of(sixR, "u1").Flags.SequenceEqual(new[] { WatchFlag.Sampled }) && Of(sixR, "u2").Flags.SequenceEqual(new[] { WatchFlag.Stalled }), "Flags: up to SampledMaxEpisodes watched is Sampled, more is Stalled");
        expect(Of(threeR, "u1") is { Watched: 1, Partial: 1 } m1 && m1.Flags.SequenceEqual(new[] { WatchFlag.Sampled, WatchFlag.MidEpisode }) && Of(threeR, "u2").Flags.SequenceEqual(new[] { WatchFlag.Sampled }), "Flags: Mid-episode only when the last thing watched was left partway");
        expect(Of(threeR, "u3") is { Watched: 2, LastEpisode: null, LastActivity: null } m3 && m3.Flags.SequenceEqual(new[] { WatchFlag.Sampled }), "Played without dates: counts as watched, no last episode, not mid-episode");

        // Grace period ends exactly GraceDays after the last finish.
        var gl = new Lib("Anna");
        var done = gl.Show("Done", "Ended", 1);
        var almost = gl.Show("Almost", "Ended", 1);
        gl.WatchAll("u1", done, 7);
        gl.WatchAll("u1", almost, 6.5);
        var glr = gl.Build(new ClearrSettings { GraceDays = 7 });
        expect(glr.Shows.Single(x => x.Name == "Done").Eligible && glr.Shows.Single(x => x.Name == "Almost") is { Eligible: false } al && al.ReasonMsg?.Code == "reason.grace", "Grace period: over exactly GraceDays after the last finish, not before");
    }

    private static void SettingsChecks(Action<bool, string> expect)
    {
        expect(CleanupScopes.Parse("shows") == CleanupScope.Shows && CleanupScopes.Parse(" Movies ") == CleanupScope.Movies && new[] { null, "", "all", "both" }.All(x => CleanupScopes.Parse(x) == CleanupScope.All), "Cleanup scope: \"shows\" or \"movies\" limits a run to that kind; anything else covers both");
        expect(new ConnectionSettings { Url = "http://sonarr:8989", ApiKey = "k" }.IsConfigured && !new ConnectionSettings { Url = "http://sonarr:8989" }.IsConfigured && !new ConnectionSettings { ApiKey = "k" }.IsConfigured && !new ConnectionSettings { Url = " ", ApiKey = "k" }.IsConfigured, "A connection is set up only with both a URL and an API key");
        var none = new[] { new NotificationSettings(), new NotificationSettings { NtfyUrl = " ", DiscordWebhookUrl = "\t", WebhookUrl = " " }, new NotificationSettings { NtfyUrl = null!, DiscordWebhookUrl = null!, WebhookUrl = null! }, new NotificationSettings { NtfyToken = "t", Language = "sv" } };
        var one = new[] { new NotificationSettings { NtfyUrl = "https://ntfy.sh/x" }, new NotificationSettings { DiscordWebhookUrl = "https://discord.example/x" }, new NotificationSettings { WebhookUrl = "https://hook.example/x" } };
        expect(none.All(n => !n.AnyTarget) && one.All(n => n.AnyTarget), "Notifications: sent when any one of ntfy, Discord or the webhook is set (blank doesn't count)");
        expect(new ClearrSettings { KeepTag = null! }.KeepTags().Count == 0 && new ClearrSettings { KeepTag = " , " }.PrimaryKeepTag() == "" && new ClearrSettings { KeepTag = " Keep , 4k" }.PrimaryKeepTag() == "Keep", "Keep tags: none set means no Keep tag at all (and the Keep button adds none)");

        // Defaults: what a new install and "Reset to defaults" start from.
        var d = new ClearrSettings();
        var n = d.Notifications;
        var h = d.Https;
        expect(d.ShowsMode == CleanupMode.DryRun && d.MoviesMode == CleanupMode.DryRun && d.DeleteSeasons && d.DeleteShows && d.RequireEndedForShowDelete && d.ProtectLatestSeasonOfContinuing && !d.IncludeSpecials
            && d.GraceDays == 7 && d.MaxDeleteGbPerRun == 50 && d.FreeSpaceTargetGb == 0 && d.KeepTag == "keep" && d.KeepFavorites && d.InactiveDays == 30 && d.SampledMaxEpisodes == 3 && d.AbandonedUsersBlockCleanup
            && !d.AllowDirectDelete && !d.WaitForRequester && d.DailyTag == "" && d.ExcludedUserIds.Count == 0 && d.ExcludedRootFolders.Count == 0 && d.RootFolderExceptions.Count == 0,
            "Defaults: a new install only previews, and every safeguard is on");
        expect(new[] { d.Jellyfin, d.Sonarr, d.Radarr, d.Seerr }.All(c => c.Url == "" && c.ApiKey == "" && !c.IsConfigured) && d.PasswordHash == "" && d.Language == "" && d.ShowsScheduleTime == "04:00" && d.MoviesScheduleTime == "04:30"
            && d.RefreshJellyfinAfterCleanup && !d.LeavingSoonCollection && d.LeavingSoonName == "Leaving soon" && d.ConfirmLetGo && !d.DebugLogging && d.SchemaVersion == ClearrSettings.CurrentSchema
            && n.NtfyUrl == "" && n.NtfyToken == "" && n.DiscordWebhookUrl == "" && n.WebhookUrl == "" && n.Language == "" && !n.IncludeDryRuns && !h.Enabled && h.Port == 8586 && h.CertificatePath == "" && h.KeyPath == "" && h.CertificatePassword == "",
            "Defaults: nothing connected, no password, schedule 04:00/04:30, no notifications, HTTPS off");
    }

    // ------------------------------------------------------------------ randomized

    private static async Task Randomized(Action<bool, string> expect, int worlds)
    {
        var violations = new List<string>();
        int deletedItems = 0, realRuns = 0, deletedMovies = 0, listedMovies = 0;
        for (var seed = 100; seed < 100 + worlds; seed++)
        {
            var rnd = new Random(seed);
            var rootRnd = new Random(seed * 7919); // separate, so adding root folders didn't change the other random choices
            var exceptionRnd = new Random(seed * 31);
            var b = new WorldBuilder(seed);
            var users = Enumerable.Range(1, rnd.Next(1, 4)).Select(i => b.User("u" + i, "User" + i)).ToList();
            var shows = new List<WorldBuilder.ShowRef>();
            for (var i = 0; i < rnd.Next(1, 6); i++)
            {
                var eps = Enumerable.Range(0, rnd.Next(1, 4)).Select(_ => rnd.Next(1, 5)).ToArray();
                var sonarrTag = rnd.Next(7) == 0 ? "keep" : null;
                var daily = rootRnd.Next(4) == 0;
                shows.Add(b.Show("Show" + i, rnd.Next(3) == 0 ? "Continuing" : "Ended", eps, inSonarr: rnd.Next(5) > 0, gbPerFile: rnd.Next(1, 5),
                    extraFile: rnd.Next(7) == 0, sonarrTags: new[] { sonarrTag, daily ? "Daily" : null, rootRnd.Next(3) == 0 ? "4K" : null }.OfType<string>().ToArray(), jellyfinTags: rnd.Next(10) == 0 ? new[] { "Keep" } : null,
                    root: rootRnd.Next(4) == 0 ? "/kids/" : "/tv/"));
            }

            var movies = new List<WorldBuilder.MovieRef>();
            for (var i = 0; i < rnd.Next(0, 5); i++)
            {
                movies.Add(b.Movie("Movie" + i, inRadarr: rnd.Next(5) > 0, gb: rnd.Next(1, 9), jellyfinTags: rnd.Next(10) == 0 ? new[] { "keep" } : rootRnd.Next(3) == 0 ? new[] { "4k" } : null, root: rootRnd.Next(4) == 0 ? "/kids-movies" : "/movies"));
            }

            foreach (var u in users)
            {
                foreach (var s in shows)
                {
                    switch (rnd.Next(7))
                    {
                        case 0: break;
                        case 1 or 5 or 6: b.WatchAll(u, s, rnd.Next(0, 60)); break;
                        case 2: b.Watch(u, s.Episodes.Take(rnd.Next(1, s.Episodes.Count + 1)), rnd.Next(0, 60)); break;
                        case 3: b.Watch(u, s.Episodes.Where(e => e.Season == 1), rnd.Next(0, 60)); break;
                        default: b.Partial(u, s.Episodes[rnd.Next(s.Episodes.Count)], rnd.Next(0, 60)); break;
                    }
                }

                foreach (var id in shows.Select(s => s.Id).Concat(shows.SelectMany(s => s.Seasons.Select(x => x.Id))).Concat(movies.Select(m => m.Id)))
                {
                    if (rnd.Next(25) == 0)
                    {
                        b.World.Favorites.Add((u, id));
                    }
                }

                foreach (var m in movies)
                {
                    if (rnd.Next(3) > 0)
                    {
                        b.WatchMovie(u, m, played: rnd.Next(5) > 0, daysAgo: rnd.Next(0, 60));
                    }
                }
            }

            // Seerr requests (a separate random stream, so the rest of the world stays the same).
            // Sometimes by someone who never watches anything: the case "Wait for the requester" exists for.
            var requesters = users.ToList();
            if (rootRnd.Next(2) == 0)
            {
                requesters.Add(b.User("u9", "User9"));
            }

            foreach (var s in shows.Where(x => rootRnd.Next(2) == 0))
            {
                var tvdb = b.World.Shows.Single(x => x.Id == s.Id).Tvdb;
                var who = requesters[rootRnd.Next(requesters.Count)];
                var seasons = rootRnd.Next(2) == 0 ? Array.Empty<int>() : s.Seasons.Select(x => x.Number).Where(_ => rootRnd.Next(2) == 0).ToArray();
                b.World.SeerrRequests.Add(("tv", tvdb + 70000, tvdb, seasons, rootRnd.Next(3) == 0 ? null : who, rootRnd.Next(5) == 0 ? "Stranger" : "User" + who[1..], rootRnd.Next(8) == 0 ? 3 : 2));
            }

            foreach (var m in movies.Where(x => rootRnd.Next(4) == 0))
            {
                var who = requesters[rootRnd.Next(requesters.Count)];
                b.World.SeerrRequests.Add(("movie", b.World.Movies.Single(x => x.Id == m.Id).Tmdb, null, Array.Empty<int>(), rootRnd.Next(3) == 0 ? null : who, "User" + who[1..], 5));
            }

            // Mode pairs (shows, movies), weighted towards mixed ones: they're where a kind mix-up would show.
            var modes = new[] { (2, 2), (2, 1), (1, 2), (2, 0), (0, 2), (2, 1), (1, 2), (1, 1), (0, 0) }[rnd.Next(9)];
            var settings = new ClearrSettings
            {
                ShowsMode = (CleanupMode)modes.Item1,
                MoviesMode = (CleanupMode)modes.Item2,
                DeleteSeasons = rnd.Next(4) > 0,
                DeleteShows = rnd.Next(4) > 0,
                RequireEndedForShowDelete = rnd.Next(4) > 0,
                ProtectLatestSeasonOfContinuing = rnd.Next(4) > 0,
                GraceDays = rnd.Next(0, 15),
                InactiveDays = rnd.Next(5, 40),
                SampledMaxEpisodes = rnd.Next(0, 4),
                AbandonedUsersBlockCleanup = rnd.Next(2) == 0,
                MaxDeleteGbPerRun = new[] { 0, 2, 5, 12, 50 }[rnd.Next(5)],
                ExcludedUserIds = users.Where(_ => rnd.Next(5) == 0).ToList(),
                KeepFavorites = rnd.Next(3) > 0,
                FreeSpaceTargetGb = rootRnd.Next(6) == 0 ? 600 : 0, // the fake drive has 500 GB free: a target above it means "clean as usual, oldest first"
                DailyTag = rootRnd.Next(2) == 0 ? "daily" : "",
                WaitForRequester = rootRnd.Next(2) == 0,
                KeepTag = rootRnd.Next(4) switch { 0 or 1 => " keep , 4k", 2 => "", _ => "keep" },
                RootFolderExceptions = shows.Select(x => x.Id).Concat(movies.Select(x => x.Id)).Where(_ => exceptionRnd.Next(6) == 0).ToList(),
                ExcludedRootFolders = rootRnd.Next(8) switch { 0 or 1 => new() { "/KIDS", "/kids-movies/" }, 2 => new() { "/tv" }, _ => new() },
            };
            var dryRun = rnd.Next(5) == 0;
            var scope = rnd.Next(5) switch { 0 => CleanupScope.Shows, 1 => CleanupScope.Movies, _ => CleanupScope.All };
            var env = await Env.StartAsync(b.World, settings);
            var keptIds = new HashSet<string>();
            foreach (var id in shows.Select(s => s.Id).Concat(shows.SelectMany(s => s.Seasons.Select(x => x.Id))).Concat(movies.Select(m => m.Id)))
            {
                if (rnd.Next(10) == 0)
                {
                    env.Keep.Set(id, true);
                    keptIds.Add(id);
                }
            }

            var filesBefore = b.World.EpisodeFiles.ToList();
            var result = await env.Engine.CleanupAsync(dryRun, true, default, scope);
            var tag = $"world {seed} (shows {settings.ShowsMode}, movies {settings.MoviesMode}, {scope}{(dryRun ? ", preview" : "")})";
            var log = b.World.Log;
            var realShows = !dryRun && scope.HasFlag(CleanupScope.Shows) && settings.ShowsMode == CleanupMode.Delete;
            var realMovies = !dryRun && scope.HasFlag(CleanupScope.Movies) && settings.MoviesMode == CleanupMode.Delete;

            // Each kind may only be touched when its own mode is Delete and the run covers it.
            if (!realShows && (log.Any(l => l.StartsWith("PUT series", StringComparison.Ordinal) || l.StartsWith("PUT episodemonitor", StringComparison.Ordinal) || l.StartsWith("DELETE episodefile", StringComparison.Ordinal)) || b.World.EpisodeFiles.Count != filesBefore.Count))
            {
                violations.Add($"{tag}: changed shows without being allowed to");
            }

            if (!realMovies && log.Any(l => l.StartsWith("PUT movie", StringComparison.Ordinal) || l.StartsWith("DELETE moviefile", StringComparison.Ordinal)))
            {
                violations.Add($"{tag}: changed movies without being allowed to");
            }

            if (!realShows && !realMovies)
            {
                await env.StopAsync();
                continue;
            }

            realRuns++;
            var oracle = new Oracle(b, settings, keptIds, DateTime.UtcNow);
            var gone = filesBefore.Where(f => !b.World.EpisodeFiles.Contains(f)).ToList();

            // Every removed file must be covered by something the independent rules allow.
            foreach (var f in gone)
            {
                var show = shows.Single(s => s.SonarrId == f.SeriesId);
                if (oracle.Daily(show))
                {
                    var number = b.World.FileEpisode[f.Id];
                    if (!oracle.EpisodeAllowed(show, f.Season, number))
                    {
                        violations.Add($"{tag}: deleted daily show {show.Name} S{f.Season}E{number} that the rules don't allow");
                    }

                    if (log.IndexOf($"PUT episodemonitor {f.SeriesId * 100000 + f.Season * 1000 + number}") is var mon && (mon < 0 || mon > log.IndexOf($"DELETE episodefile {f.Id}")))
                    {
                        violations.Add($"{tag}: deleted daily show {show.Name} S{f.Season}E{number} before unmonitoring the episode");
                    }

                    continue;
                }

                var asShow = settings.DeleteShows && oracle.ShowAllowed(show);
                var asSeason = settings.DeleteSeasons && oracle.SeasonAllowed(show, f.Season);
                if (!asShow && !asSeason)
                {
                    violations.Add($"{tag}: deleted a file of {show.Name} S{f.Season} that the rules don't allow");
                }
            }

            foreach (var m in movies.Where(m => m.RadarrId != null && b.World.RadarrMovies[m.RadarrId.Value]["movieFile"] == null))
            {
                if (!oracle.MovieAllowed(m))
                {
                    violations.Add($"{tag}: deleted movie {m.Name} that the rules don't allow");
                }
            }

            // Unmonitor before delete, for every item.
            foreach (var del in log.Where(l => l.StartsWith("DELETE episodefile", StringComparison.Ordinal)))
            {
                var fid = int.Parse(del.Split(' ')[2]);
                var series = filesBefore.Single(f => f.Id == fid).SeriesId;
                if (oracle.Daily(shows.Single(s => s.SonarrId == series)))
                {
                    continue; // checked per episode above
                }

                if (log.IndexOf($"PUT series {series}") is var put && (put < 0 || put > log.IndexOf(del)))
                {
                    violations.Add($"{tag}: deleted a file of series {series} before unmonitoring it");
                }
            }

            // Per-run size limit: a scheduled run never removes more than the limit, not even one big item.
            var done = result.Actions.Where(a => a.Action == "Deleted").ToList();
            deletedItems += done.Count;
            deletedMovies += done.Count(a => a.Kind == "Movie");
            listedMovies += result.Actions.Count(a => a.Kind == "Movie" && a.Action == "WouldDelete");
            if (settings.MaxDeleteGbPerRun > 0 && done.Sum(a => a.Bytes) > settings.MaxDeleteGbPerRun * GB)
            {
                violations.Add($"{tag}: deleted {done.Sum(a => a.Bytes) / GB} GB with a {settings.MaxDeleteGbPerRun} GB limit");
            }

            // Bytes reported match what actually went.
            var reported = done.Where(a => a.Kind != "Movie").Sum(a => a.Bytes);
            if (reported != gone.Sum(f => f.Size))
            {
                violations.Add($"{tag}: history says {reported} bytes of episodes deleted, but {gone.Sum(f => f.Size)} went");
            }

            await env.StopAsync();
        }

        foreach (var v in violations.Take(10))
        {
            Console.WriteLine("    " + v);
        }

        expect(violations.Count == 0, $"Randomized: {worlds} random libraries, {realRuns} real cleanups, {deletedItems} items deleted, {violations.Count} rule violations");
        // The thresholds assume the full 300 worlds; fewer (CLEARR_SAFETY_WORLDS) are a quicker, weaker run.
        expect(worlds < 300 || (realRuns > 40 && deletedItems > 40 && deletedMovies > 5 && listedMovies > 5), $"Randomized: the random libraries actually exercise deletion ({deletedMovies} movies removed, {listedMovies} movies only listed in mixed runs)");
    }

    /// <summary>The cleanup rules written out again from the README, independent of Analyzer.</summary>
    private sealed class Oracle
    {
        private readonly WorldBuilder _b;
        private readonly ClearrSettings _s;
        private readonly HashSet<string> _kept;
        private readonly DateTime _now;

        public Oracle(WorldBuilder b, ClearrSettings s, HashSet<string> kept, DateTime now)
        {
            _b = b;
            _s = s;
            _kept = kept;
            _now = now;
        }

        private bool TagKept(IEnumerable<string> tags) => tags.Any(t => (_s.KeepTag ?? "").Split(',').Any(k => k.Trim().Length > 0 && string.Equals(k.Trim(), t, StringComparison.OrdinalIgnoreCase)));

        private bool Favourite(string id) => _s.KeepFavorites && _b.World.Favorites.Any(f => f.Item == id && !_s.ExcludedUserIds.Contains(f.User));

        private bool RootKept(string id, string? root) => root != null && !_s.RootFolderExceptions.Contains(id)
            && _s.ExcludedRootFolders.Any(x => string.Equals(x.TrimEnd('/'), root.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

        private bool ShowKept(WorldBuilder.ShowRef show) => _kept.Contains(show.Id) || TagKept(show.JellyfinTags) || TagKept(show.SonarrTags) || Favourite(show.Id) || RootKept(show.Id, show.Root);

        public bool Daily(WorldBuilder.ShowRef show) =>
            _s.DailyTag.Length > 0 && show.SonarrId != null && show.SonarrTags.Any(t => string.Equals(t, _s.DailyTag, StringComparison.OrdinalIgnoreCase));

        /// <summary>Daily shows: one episode, when its show and season aren't kept and everyone who started it is done.</summary>
        public bool EpisodeAllowed(WorldBuilder.ShowRef show, int season, int number)
        {
            var seasonId = show.Seasons.SingleOrDefault(x => x.Number == season).Id;
            var ep = show.Episodes.SingleOrDefault(e => e.Season == season && e.Number == number);
            if (!Daily(show) || ep == null || seasonId == null || ShowKept(show) || _kept.Contains(seasonId) || Favourite(seasonId))
            {
                return false;
            }

            return Done(new List<string> { ep.Id });
        }

        /// <summary>The tracked Jellyfin user behind a Seerr request (by Jellyfin id, else by name), or null.</summary>
        private string? Requester((string Type, int? Tmdb, int? Tvdb, int[] Seasons, string? JellyfinUserId, string Name, int Status) r)
        {
            var uid = r.JellyfinUserId ?? _b.World.Users.FirstOrDefault(u => string.Equals(u.Name, r.Name, StringComparison.OrdinalIgnoreCase)).Id;
            return uid != null && r.Status != 3 && !_s.ExcludedUserIds.Contains(uid) ? uid : null;
        }

        private bool PlayedAll(string uid, IEnumerable<string> items) => items.All(i => _b.World.UserData.TryGetValue((uid, i), out var d) && d.Played);

        private IEnumerable<(string Uid, int[] Seasons)> ShowRequesters(WorldBuilder.ShowRef show)
        {
            var tvdb = _b.World.Shows.Single(x => x.Id == show.Id).Tvdb;
            return _s.WaitForRequester
                ? _b.World.SeerrRequests.Where(r => r.Type == "tv" && r.Tvdb == tvdb).Select(r => (Requester(r), r.Seasons)).Where(x => x.Item1 != null).Select(x => (x.Item1!, x.Seasons))
                : Enumerable.Empty<(string, int[])>();
        }

        private bool RequestersDone(WorldBuilder.ShowRef show, int season) =>
            ShowRequesters(show).Where(r => r.Seasons.Length == 0 || r.Seasons.Contains(season))
                .All(r => PlayedAll(r.Uid, show.Episodes.Where(e => e.Season == season).Select(e => e.Id)));

        public bool SeasonAllowed(WorldBuilder.ShowRef show, int season)
        {
            if (Daily(show) || !RequestersDone(show, season))
            {
                return false;
            }

            var maxSeason = show.Seasons.Max(x => x.Number);
            var seasonId = show.Seasons.Single(x => x.Number == season).Id;
            if (ShowKept(show) || _kept.Contains(seasonId) || Favourite(seasonId))
            {
                return false;
            }

            if (_s.ProtectLatestSeasonOfContinuing && show.Status == "Continuing" && season == maxSeason)
            {
                return false;
            }

            return NoUnseenFiles(show, season) && Done(show.Episodes.Where(e => e.Season == season).Select(e => e.Id).ToList());
        }

        public bool ShowAllowed(WorldBuilder.ShowRef show)
        {
            if (Daily(show) || show.Seasons.Any(x => !RequestersDone(show, x.Number)))
            {
                return false;
            }

            if (ShowKept(show) || show.Seasons.Any(x => _kept.Contains(x.Id) || Favourite(x.Id)))
            {
                return false;
            }

            if (_s.RequireEndedForShowDelete && show.Status != "Ended")
            {
                return false;
            }

            return show.Seasons.All(x => NoUnseenFiles(show, x.Number)) && Done(show.Episodes.Select(e => e.Id).ToList());
        }

        public bool MovieAllowed(WorldBuilder.MovieRef m) =>
            !_kept.Contains(m.Id) && !TagKept(m.JellyfinTags) && !Favourite(m.Id) && !RootKept(m.Id, m.Root) && Done(new List<string> { m.Id })
            && (!_s.WaitForRequester || _b.World.SeerrRequests.Where(r => r.Type == "movie" && r.Tmdb == _b.World.Movies.Single(x => x.Id == m.Id).Tmdb)
                .Select(Requester).OfType<string>().All(uid => PlayedAll(uid, new[] { m.Id })));

        private bool NoUnseenFiles(WorldBuilder.ShowRef show, int season) =>
            _b.World.EpisodeFiles.Count(f => f.SeriesId == show.SonarrId && f.Season == season) <= show.Episodes.Count(e => e.Season == season);

        /// <summary>Everyone (not excluded) who started it finished it, or dropped off and that's allowed; somebody finished; grace passed.</summary>
        private bool Done(List<string> items)
        {
            var anyFinished = false;
            var lastFinish = DateTime.MinValue;
            foreach (var (uid, _) in _b.World.Users)
            {
                if (_s.ExcludedUserIds.Contains(uid))
                {
                    continue;
                }

                var data = items.Select(i => _b.World.UserData.TryGetValue((uid, i), out var d) ? d : ((bool, long, DateTime)?)null).ToList();
                var played = data.Count(d => d is { Item1: true });
                var partial = data.Count(d => d is { Item1: false, Item2: > 0 });
                if (played == 0 && partial == 0)
                {
                    continue;
                }

                var last = data.Where(d => d is { Item1: true } || d is { Item1: false, Item2: > 0 }).Max(d => d!.Value.Item3);
                if (played == items.Count)
                {
                    anyFinished = true;
                    lastFinish = last > lastFinish ? last : lastFinish;
                    continue;
                }

                var droppedOff = (_now - last).TotalDays >= Math.Max(1, _s.InactiveDays);
                if (!droppedOff || _s.AbandonedUsersBlockCleanup)
                {
                    return false;
                }
            }

            return anyFinished && lastFinish.AddDays(_s.GraceDays) <= _now;
        }
    }

    // ------------------------------------------------------------------ plumbing

    private sealed class Env
    {
        private Microsoft.AspNetCore.Builder.WebApplication _app = null!;
        private string _tmp = "";

        public FakeWorld World { get; private set; } = null!;

        public SettingsStore Settings { get; private set; } = null!;

        public KeepStore Keep { get; private set; } = null!;

        public HistoryStore History { get; private set; } = null!;

        public ClearrEngine Engine { get; private set; } = null!;

        public ClearrEngine DirectEngine { get; private set; } = null!;

        public FakeDeleter Deleter { get; } = new();

        public string Url { get; private set; } = "";

        public static async Task<Env> StartAsync(FakeWorld w, ClearrSettings s)
        {
            var e = new Env { World = w };
            var (app, url) = await FakeServers.StartAsync(w);
            e._app = app;
            e.Url = url;
            e._tmp = Path.Combine(Path.GetTempPath(), "clearr-safety-" + Guid.NewGuid().ToString("N")[..8]);
            var paths = new ConfigPaths(e._tmp);
            e.Settings = new SettingsStore(paths);
            e.Keep = new KeepStore(paths);
            e.History = new HistoryStore(paths);
            s.Jellyfin = new() { Url = url + "/jf", ApiKey = "jf-key" };
            s.Sonarr = new() { Url = url + "/sonarr", ApiKey = "sonarr-key" };
            s.Radarr = new() { Url = url + "/radarr", ApiKey = "radarr-key" };
            s.AllowDirectDelete = true;
            if (w.SeerrRequests.Count > 0)
            {
                s.Seerr = new() { Url = url + "/seerr", ApiKey = "seerr-key" };
            }

            e.Settings.Save(s);
            var f = new SimpleFactory();
            var source = new JellyfinApiSource(f, e.Settings.Get);
            e.Engine = new ClearrEngine(f, e.Settings.Get, source, e.Keep, e.History, NullLogger.Instance);
            e.DirectEngine = new ClearrEngine(f, e.Settings.Get, source, e.Keep, e.History, NullLogger.Instance, e.Deleter);
            return e;
        }

        public void Mode(CleanupMode m)
        {
            var s = Settings.Get();
            s.SetModes(m);
            Settings.Save(s);
        }

        public async Task StopAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            try
            {
                Directory.Delete(_tmp, true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Builds fake libraries with matching Jellyfin, Sonarr and Radarr state.</summary>
    internal sealed class WorldBuilder
    {
        private readonly DateTime _now = DateTime.UtcNow;
        private int _sonarrId;
        private int _radarrId;
        private int _fileId;
        private int _tvdb = 1000;

        public WorldBuilder(int seed) => Seed = seed;

        public int Seed { get; }

        public FakeWorld World { get; } = new();

        public record ShowRef(string Id, string Name, string Status, int? SonarrId, List<(string Id, int Number)> Seasons, List<FakeWorld.Ep> Episodes, string[] JellyfinTags, string[] SonarrTags, string? Root);

        public record MovieRef(string Id, string Name, int? RadarrId, string[] JellyfinTags, string? Root);

        private static string NewId() => Guid.NewGuid().ToString("N");

        public string User(string id, string name)
        {
            World.Users.Add((id, name));
            return id;
        }

        public ShowRef Show(string name, string status, int[] eps, bool inSonarr, int gbPerFile, bool extraFile = false, string[]? sonarrTags = null, string[]? jellyfinTags = null, string root = "/tv/")
        {
            var show = new FakeWorld.Show(NewId(), name, status, ++_tvdb, new(), (jellyfinTags ?? Array.Empty<string>()).ToList());
            var episodes = new List<FakeWorld.Ep>();
            for (var s = 1; s <= eps.Length; s++)
            {
                var seasonId = NewId();
                show.Seasons.Add((seasonId, s));
                for (var e = 1; e <= eps[s - 1]; e++)
                {
                    var ep = new FakeWorld.Ep(NewId(), show.Id, seasonId, s, e);
                    World.Episodes.Add(ep);
                    episodes.Add(ep);
                }
            }

            World.Shows.Add(show);
            int? sid = null;
            if (inSonarr)
            {
                sid = ++_sonarrId;
                var tagIds = (sonarrTags ?? Array.Empty<string>()).Select(t =>
                {
                    var existing = World.SonarrTags.FirstOrDefault(x => x.Value == t).Key;
                    if (existing == 0)
                    {
                        existing = World.SonarrTags.Count + 1;
                        World.SonarrTags[existing] = t;
                    }

                    return (JsonNode)existing;
                }).ToArray();
                World.SonarrSeries[sid.Value] = new JsonObject
                {
                    ["id"] = sid,
                    ["title"] = name,
                    ["tvdbId"] = show.Tvdb,
                    ["rootFolderPath"] = root,
                    ["path"] = root.TrimEnd('/') + "/" + name,
                    ["monitored"] = true,
                    ["tags"] = new JsonArray(tagIds),
                    ["seasons"] = new JsonArray(Enumerable.Range(0, eps.Length + 1).Select(n => (JsonNode)new JsonObject { ["seasonNumber"] = n, ["monitored"] = n > 0 }).ToArray()),
                };
                for (var s = 1; s <= eps.Length; s++)
                {
                    var count = eps[s - 1] + (extraFile && s == eps.Length ? 1 : 0);
                    for (var e = 0; e < count; e++)
                    {
                        World.EpisodeFiles.Add((++_fileId, sid.Value, s, gbPerFile * GB));
                        World.FileEpisode[_fileId] = e + 1;
                    }
                }
            }

            return new ShowRef(show.Id, name, status, sid, show.Seasons, episodes, jellyfinTags ?? Array.Empty<string>(), inSonarr ? sonarrTags ?? Array.Empty<string>() : Array.Empty<string>(), inSonarr ? root : null);
        }

        public MovieRef Movie(string name, bool inRadarr, int gb, string[]? jellyfinTags = null, string root = "/movies")
        {
            var m = new FakeWorld.Movie(NewId(), name, 2020, ++_tvdb, (jellyfinTags ?? Array.Empty<string>()).ToList());
            World.Movies.Add(m);
            int? rid = null;
            if (inRadarr)
            {
                rid = ++_radarrId;
                World.RadarrMovies[rid.Value] = new JsonObject
                {
                    ["id"] = rid,
                    ["title"] = name,
                    ["tmdbId"] = m.Tmdb,
                    ["rootFolderPath"] = root,
                    ["monitored"] = true,
                    ["hasFile"] = true,
                    ["tags"] = new JsonArray(),
                    ["movieFile"] = new JsonObject { ["id"] = 5000 + rid, ["size"] = gb * GB },
                };
            }

            return new MovieRef(m.Id, name, rid, jellyfinTags ?? Array.Empty<string>(), inRadarr ? root : null);
        }

        public void Watch(string user, IEnumerable<FakeWorld.Ep> eps, int daysAgo)
        {
            foreach (var e in eps)
            {
                World.UserData[(user, e.Id)] = (true, 0, _now.AddDays(-daysAgo).AddMinutes(-60 + e.Number));
            }
        }

        public void WatchAll(string user, ShowRef show, int daysAgo) => Watch(user, show.Episodes, daysAgo);

        public void Partial(string user, FakeWorld.Ep ep, int daysAgo) => World.UserData[(user, ep.Id)] = (false, 6_000_000_000, _now.AddDays(-daysAgo));

        public void WatchMovie(string user, MovieRef m, bool played, int daysAgo) =>
            World.UserData[(user, m.Id)] = (played, played ? 0 : 20_000_000_000, _now.AddDays(-daysAgo));
    }
}
