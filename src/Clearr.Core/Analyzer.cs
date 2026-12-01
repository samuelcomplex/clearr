using System.Globalization;

namespace Clearr.Core;

/// <summary>
/// The heart of Clearr: who started what, who finished it, who dropped off,
/// and whether a season/show/movie is clear to remove. Pure: no I/O.
/// </summary>
public static partial class Analyzer
{
    /// <param name="directDeleteAvailable">The host can delete through Jellyfin (the plugin). Combined with the AllowDirectDelete setting.</param>
    public static WatchReport Build(LibrarySnapshot lib, ClearrSettings s, Func<string, bool> keptInClearr, DateTime now, bool directDeleteAvailable = false)
    {
        var direct = directDeleteAvailable && s.AllowDirectDelete;
        var excluded = new HashSet<string>(s.ExcludedUserIds ?? new(), StringComparer.OrdinalIgnoreCase);
        var users = lib.Users.Where(u => !excluded.Contains(u.Id)).ToList();

        var report = new WatchReport
        {
            GeneratedAt = now,
            TrackedUsers = users.Select(u => u.Name).ToList(),
            SonarrConnected = lib.SonarrConnected,
            RadarrConnected = lib.RadarrConnected,
            Warnings = lib.Warnings.ToList(),
            DirectDelete = direct,
        };

        foreach (var show in lib.Shows.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var r = AnalyzeShow(show, lib, s, users, keptInClearr, now, direct);
            if (r != null)
            {
                report.Shows.Add(r);
            }
        }

        foreach (var movie in lib.Movies.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            report.Movies.Add(AnalyzeMovie(movie, lib, s, users, keptInClearr, now, direct));
        }

        return report;
    }

    private static ShowReport? AnalyzeShow(ShowInfo show, LibrarySnapshot lib, ClearrSettings s, List<MediaUser> users, Func<string, bool> keptInClearr, DateTime now, bool direct)
    {
        var seasons = show.Seasons
            .Where(x => x.Episodes.Count > 0 && (s.IncludeSpecials || x.Number != 0))
            .OrderBy(x => x.Number ?? int.MaxValue)
            .ToList();
        if (seasons.Count == 0)
        {
            return null;
        }

        var allEpisodes = seasons.SelectMany(x => x.Episodes).ToList();
        var (showKept, showKeptBy) = Kept(show.Id, show.Tags, show.ArrKeepTag, "Sonarr", s, keptInClearr, lib, users, show.ArrRootFolder);

        var r = new ShowReport
        {
            ShowId = show.Id,
            Name = show.Name,
            Status = show.Status,
            EpisodeCount = allEpisodes.Count,
            Kept = showKept,
            KeptBy = showKeptBy,
            Managed = show.ArrId.HasValue,
            LetGo = RootFolders.Excluded(show.ArrRootFolder, s) && s.RootFolderExceptions.Contains(show.Id, StringComparer.OrdinalIgnoreCase),
            ArrId = show.ArrId,
            Via = lib.SonarrConnected && show.ArrId.HasValue ? "Sonarr" : direct ? "Jellyfin" : null,
            TvdbId = show.ProviderIds.TryGetValue("Tvdb", out var tvdb) ? tvdb : null,
        };

        var maxSeason = seasons.Where(x => x.Number > 0).Select(x => x.Number!.Value).DefaultIfEmpty(-1).Max();
        var continuing = string.Equals(show.Status, "Continuing", StringComparison.OrdinalIgnoreCase);
        var notManaged = !direct && lib.SonarrConnected && !show.ArrId.HasValue ? new Msg("block.notInSonarr") : null;
        var noSonarr = !direct && !lib.SonarrConnected ? new Msg("block.sonarrOff") : null;

        foreach (var season in seasons)
        {
            var (seasonKept, seasonKeptBy) = Kept(season.Id, season.Tags, null, null, s, keptInClearr, lib, users, null);
            var sr = new SeasonReport
            {
                SeasonId = season.Id,
                Number = season.Number,
                Name = string.IsNullOrWhiteSpace(season.Name) ? $"Season {season.Number}" : season.Name,
                EpisodeCount = season.Episodes.Count,
                Kept = seasonKept,
                KeptBy = seasonKeptBy,
            };
            foreach (var u in users)
            {
                sr.Users.Add(Measure(u, season.Episodes, lib, s, now));
            }

            Msg? block = null;
            if (s.ProtectLatestSeasonOfContinuing && continuing && season.Number == maxSeason)
            {
                block = new Msg("block.newestSeason");
            }

            var seasonUsers = sr.Users;
            var (requestedBy, waiting) = Requesters(show.Requests.Where(q => q.Seasons.Count == 0 || (season.Number.HasValue && q.Seasons.Contains(season.Number.Value))), uid => Finished(seasonUsers, uid), users, s);
            sr.RequestedBy = requestedBy;

            (sr.Eligible, sr.ReasonMsg) = Decide(sr.Users, s, now, showKept || seasonKept, block ?? waiting ?? noSonarr ?? notManaged, showKept ? showKeptBy : seasonKeptBy);
            sr.Reason = sr.ReasonMsg.ToString();
            r.Seasons.Add(sr);
        }

        foreach (var u in users)
        {
            r.Users.Add(Measure(u, allEpisodes, lib, s, now));
        }

        Msg? showBlock = null;
        if (s.RequireEndedForShowDelete && !string.Equals(show.Status, "Ended", StringComparison.OrdinalIgnoreCase))
        {
            showBlock = show.Status != null ? new Msg("block.showStatus", new() { ["status"] = show.Status }) : new Msg("block.showStatusUnknown");
        }
        else if (r.Seasons.Any(x => x.Kept))
        {
            showBlock = new Msg("block.seasonKept");
        }

        // A requester is done with the show when they've finished every season they asked for (all of them for a whole-show request).
        bool ShowFinished(string uid)
        {
            var mine = show.Requests.Where(q => q.UserId == uid).ToList();
            var wanted = r.Seasons.Where(x => mine.Any(q => q.Seasons.Count == 0 || (x.Number.HasValue && q.Seasons.Contains(x.Number.Value)))).ToList();
            return wanted.All(x => Finished(x.Users, uid));
        }

        var (showRequestedBy, showWaiting) = Requesters(show.Requests, ShowFinished, users, s);
        r.RequestedBy = showRequestedBy;
        (r.Eligible, r.ReasonMsg) = Decide(r.Users, s, now, showKept, showBlock ?? showWaiting ?? noSonarr ?? notManaged, showKeptBy);
        r.Reason = r.ReasonMsg.ToString();

        // Daily shows: never removed whole or by season; each watched episode goes on its own, through Sonarr only.
        if (s.DailyTag.Length > 0 && show.ArrId.HasValue && show.ArrTags.Any(t => string.Equals(t, s.DailyTag, StringComparison.OrdinalIgnoreCase)))
        {
            r.Daily = true;
            var keptSeasons = r.Seasons.Where(x => x.Kept).Select(x => x.SeasonId).ToHashSet();
            if (!showKept && lib.SonarrConnected)
            {
                foreach (var season in seasons.Where(x => x.Number.HasValue && !keptSeasons.Contains(x.Id)))
                {
                    foreach (var ep in season.Episodes.Where(e => e.Number.HasValue))
                    {
                        var progress = users.Select(u => Measure(u, new List<EpisodeInfo> { ep }, lib, s, now)).ToList();
                        var (ok, why) = Decide(progress, s, now, false, null);
                        if (ok)
                        {
                            r.ReadyEpisodes.Add(new EpisodeReport { EpisodeId = ep.Id, Season = season.Number!.Value, Number = ep.Number!.Value, ReasonMsg = why });
                        }
                    }
                }
            }

            var daily = new Msg("reason.daily", new() { ["count"] = r.ReadyEpisodes.Count });
            r.Eligible = false;
            r.ReasonMsg = daily;
            r.Reason = daily.ToString();
            foreach (var sr in r.Seasons)
            {
                sr.Eligible = false;
                sr.ReasonMsg = daily;
                sr.Reason = sr.ReasonMsg.ToString();
            }
        }

        return r;
    }

    private static MovieReport AnalyzeMovie(MovieInfo movie, LibrarySnapshot lib, ClearrSettings s, List<MediaUser> users, Func<string, bool> keptInClearr, DateTime now, bool direct)
    {
        var (kept, keptBy) = Kept(movie.Id, movie.Tags, movie.ArrKeepTag, "Radarr", s, keptInClearr, lib, users, movie.ArrRootFolder);
        var r = new MovieReport
        {
            MovieId = movie.Id,
            Name = movie.Name,
            Year = movie.Year,
            Kept = kept,
            KeptBy = keptBy,
            Managed = movie.ArrId.HasValue,
            LetGo = RootFolders.Excluded(movie.ArrRootFolder, s) && s.RootFolderExceptions.Contains(movie.Id, StringComparer.OrdinalIgnoreCase),
            ArrId = movie.ArrId,
            Via = lib.RadarrConnected && movie.ArrId.HasValue ? "Radarr" : direct ? "Jellyfin" : null,
        };

        var single = new List<EpisodeInfo> { new() { Id = movie.Id } };
        foreach (var u in users)
        {
            var p = Measure(u, single, lib, s, now);
            p.LastEpisode = null;
            r.Users.Add(p);
        }

        Msg? block = r.Via != null ? null
            : !lib.RadarrConnected ? new Msg("block.radarrOff")
            : new Msg("block.notInRadarr");
        var (requestedBy, waiting) = Requesters(movie.Requests, uid => Finished(r.Users, uid), users, s);
        r.RequestedBy = requestedBy;
        (r.Eligible, r.ReasonMsg) = Decide(r.Users, s, now, kept, block ?? waiting, keptBy);
        r.Reason = r.ReasonMsg.ToString();
        return r;
    }

    private static bool Finished(List<UserProgress> progress, string uid) =>
        progress.FirstOrDefault(u => u.UserId == uid)?.Status == WatchStatus.Finished;

    /// <summary>
    /// Who asked for it (one entry per person) and, with "Wait for the requester" on, the block while a tracked
    /// requester hasn't finished it. Requesters Clearr couldn't match to a Jellyfin user, or ignored users, never block.
    /// </summary>
    private static (List<RequestReport>, Msg?) Requesters(IEnumerable<MediaRequest> requests, Func<string, bool> finished, List<MediaUser> tracked, ClearrSettings s)
    {
        var people = requests
            .GroupBy(q => q.UserId.Length > 0 ? q.UserId : "name:" + q.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(q => new RequestReport { Name = q.Name, UserId = q.UserId.Length > 0 ? q.UserId : null, Finished = q.UserId.Length > 0 && finished(q.UserId) })
            .ToList();
        var waiting = people.Where(p => p.UserId != null && !p.Finished && tracked.Any(u => u.Id == p.UserId)).Select(p => p.Name).ToList();
        return (people, s.WaitForRequester && waiting.Count > 0 ? new Msg("block.requester", new() { ["names"] = string.Join(", ", waiting) }) : null);
    }

    private static (bool, string?) Kept(string id, List<string> tags, string? arrKeepTag, string? arrName, ClearrSettings s, Func<string, bool> keptInClearr, LibrarySnapshot lib, List<MediaUser> users, string? rootFolder)
    {
        if (keptInClearr(id))
        {
            return (true, "Clearr");
        }

        if (arrKeepTag != null)
        {
            // The first Keep tag is the one Clearr's Keep button toggles; any other one has to be removed in Sonarr/Radarr.
            return (true, string.Equals(arrKeepTag, s.PrimaryKeepTag(), StringComparison.OrdinalIgnoreCase) ? arrName + " tag" : arrName + " tag " + arrKeepTag);
        }

        if (RootFolders.Excluded(rootFolder, s) && !s.RootFolderExceptions.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            return (true, "Root folder");
        }

        if (s.MatchKeepTag(tags) != null)
        {
            return (true, "Jellyfin tag");
        }

        // Favourites of tracked (not ignored) users.
        if (s.KeepFavorites && lib.Favorites.TryGetValue(id, out var fans) && users.Any(u => fans.Contains(u.Id)))
        {
            return (true, "Favourite");
        }

        return (false, null);
    }

    internal static UserProgress Measure(MediaUser user, List<EpisodeInfo> episodes, LibrarySnapshot lib, ClearrSettings s, DateTime now)
    {
        var p = new UserProgress { UserId = user.Id, UserName = user.Name, Total = episodes.Count };
        EpisodeInfo? last = null;
        var lastPartial = false;

        foreach (var ep in episodes)
        {
            var d = lib.Get(ep.Id, user.Id);
            if (d is null)
            {
                continue;
            }

            var partial = !d.Played && d.PositionTicks > 0;
            if (d.Played)
            {
                p.Watched++;
            }
            else if (partial)
            {
                p.Partial++;
            }

            if ((d.Played || partial) && d.LastPlayed.HasValue && (!p.LastActivity.HasValue || d.LastPlayed.Value >= p.LastActivity.Value))
            {
                p.LastActivity = d.LastPlayed;
                last = ep;
                lastPartial = partial;
            }
        }

        if (p.Watched == 0 && p.Partial == 0)
        {
            return p;
        }

        if (last != null)
        {
            p.LastEpisode = string.Format(CultureInfo.InvariantCulture, "S{0:00}E{1:00}", last.Season ?? 0, last.Number ?? 0);
        }

        if (p.Watched == p.Total)
        {
            p.Status = WatchStatus.Finished;
            p.FinishedAt = p.LastActivity;
            return p;
        }

        p.Status = WatchStatus.InProgress;
        var inactive = !p.LastActivity.HasValue || (now - p.LastActivity.Value).TotalDays >= Math.Max(1, s.InactiveDays);
        if (inactive)
        {
            p.Flags.Add(p.Watched <= Math.Max(0, s.SampledMaxEpisodes) ? WatchFlag.Sampled : WatchFlag.Stalled);
            if (lastPartial)
            {
                p.Flags.Add(WatchFlag.MidEpisode);
            }
        }

        return p;
    }

    /// <summary>Why something everyone finished stays: names what keeps it (a Keep, a tag, the root folder, a favourite).</summary>
    public static Msg KeptReason(string? keptBy)
    {
        var named = keptBy == null ? null : ArrTagNamed().Match(keptBy);
        return keptBy switch
        {
            "Clearr" => new Msg("reason.keptClearr"),
            "Sonarr tag" or "Radarr tag" => new Msg("reason.keptArrTag", new() { ["app"] = keptBy[..6] }),
            "Jellyfin tag" => new Msg("reason.keptJellyfinTag"),
            "Root folder" => new Msg("reason.keptRootFolder"),
            "Favourite" => new Msg("reason.keptFavourite"),
            _ when named is { Success: true } => new Msg("reason.keptArrTagNamed", new() { ["app"] = named.Groups[1].Value, ["tag"] = named.Groups[2].Value }),
            _ => new Msg("reason.kept"),
        };
    }

    [System.Text.RegularExpressions.GeneratedRegex("^(Sonarr|Radarr) tag (.+)$")]
    private static partial System.Text.RegularExpressions.Regex ArrTagNamed();

    internal static (bool, Msg) Decide(List<UserProgress> users, ClearrSettings s, DateTime now, bool kept, Msg? block, string? keptBy = null)
    {
        var starters = users.Where(u => u.Status != WatchStatus.NotStarted).ToList();
        if (starters.Count == 0)
        {
            return (false, new Msg("reason.notStarted"));
        }

        var counted = s.AbandonedUsersBlockCleanup ? starters : starters.Where(u => !u.IsAbandoned).ToList();
        var finished = counted.Where(u => u.Status == WatchStatus.Finished).ToList();
        var waiting = counted.Where(u => u.Status != WatchStatus.Finished).ToList();

        if (waiting.Count > 0)
        {
            return (false, new Msg("reason.waiting", new() { ["people"] = waiting.Select(u => new PersonArg(u.UserName, u.Watched, u.Total, u.Flags.ToList())).ToList() }));
        }

        if (finished.Count == 0)
        {
            return (false, new Msg("reason.allDropped"));
        }

        if (kept)
        {
            return (false, KeptReason(keptBy));
        }

        if (block != null)
        {
            return (false, new Msg("reason.blocked", new() { ["block"] = block }));
        }

        var lastFinish = finished.Where(u => u.FinishedAt.HasValue).Select(u => u.FinishedAt!.Value).DefaultIfEmpty(DateTime.MinValue).Max();
        if (lastFinish != DateTime.MinValue)
        {
            var graceEnds = lastFinish.AddDays(Math.Max(0, s.GraceDays));
            if (graceEnds > now)
            {
                return (false, new Msg("reason.grace", new() { ["until"] = graceEnds.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }));
            }
        }

        var names = string.Join(", ", finished.Select(u => u.UserName));
        var skipped = starters.Count - counted.Count;
        return (true, skipped > 0
            ? new Msg("reason.readyIgnored", new() { ["names"] = names, ["ignored"] = skipped })
            : new Msg("reason.ready", new() { ["names"] = names }));
    }
}
