using System.Text.Json.Nodes;
using Clearr.Core;

namespace Clearr.Clients;

/// <summary>Reads users, shows, seasons, episodes, movies and each user's played/resume state.</summary>
public class JellyfinClient
{
    /// <summary>Scales the pauses while waiting for Jellyfin to update a collection. Tests set it near 0; real servers need the full waits.</summary>
    public static double CollectionWaitScale { get; set; } = 1.0;

    private const int Page = 1000;

    /// <summary>Requests in flight at once: fast on big libraries, gentle on small servers.</summary>
    private const int Parallel = 4;
    private static readonly string[] StateFilters = { "IsPlayed", "IsResumable" };
    private readonly HttpApi _api;

    public JellyfinClient(HttpClient http, ConnectionSettings c, Microsoft.Extensions.Logging.ILogger? log = null)
    {
        var key = c.ApiKey.Trim();
        _api = new HttpApi(http, "Jellyfin", c.Url, r => r.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{key}\""), log);
    }

    public async Task<string> TestAsync(CancellationToken ct)
    {
        var info = await _api.GetAsync("System/Info", ct);
        return $"Connected to Jellyfin {info.Str("Version")} ({info.Str("ServerName")})";
    }

    public async Task<List<MediaUser>> GetUsersAsync(CancellationToken ct)
    {
        var users = await _api.GetAsync("Users", ct);
        return users.Arr()
            .Where(u => !u["Policy"].Bool("IsDisabled"))
            .Select(u => new MediaUser(u.Str("Id")!, u.Str("Name") ?? "?"))
            .ToList();
    }

    /// <summary>Makes a collection (BoxSet) hold exactly these items; created when it doesn't exist yet.</summary>
    public async Task<(int Added, int Removed, IReadOnlyCollection<string> NotAdded)> SyncCollectionAsync(string name, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        // Collections are only listed for a user, so look as an administrator. All of them, matched by name:
        // Jellyfin's search doesn't find a collection it has only just created.
        var users = (await _api.GetAsync("Users", ct)).Arr().ToList();
        var admin = users.FirstOrDefault(u => u["Policy"].Bool("IsAdministrator")) ?? users.FirstOrDefault();
        var asUser = admin?.Str("Id") is string uid ? "&userId=" + uid : "";
        var found = await _api.GetAsync("Items?Recursive=true&IncludeItemTypes=BoxSet&EnableImages=false" + asUser, ct);
        var collection = found?["Items"].Arr().FirstOrDefault(i => string.Equals(i.Str("Name"), name, StringComparison.OrdinalIgnoreCase));
        var wanted = new HashSet<string>(itemIds, StringComparer.OrdinalIgnoreCase);
        string id;
        var createdWith = new List<string>();
        if (collection?.Str("Id") is string existing)
        {
            id = existing;
        }
        else
        {
            if (wanted.Count == 0)
            {
                return (0, 0, Array.Empty<string>());
            }

            // Create it with its first items in the same call: items added to a collection Jellyfin is still setting up
            // can get lost (seen on Jellyfin 10.11+ in the compatibility check).
            var first = wanted.Take(40).ToList();
            var created = await _api.PostAsync("Collections?Name=" + Uri.EscapeDataString(name) + "&Ids=" + string.Join(',', first), null, ct);
            id = created.Str("Id") ?? throw new ApiException("Jellyfin didn't return the new collection");
            createdWith = first;
        }

        async Task<HashSet<string>> Members() => (await _api.GetAsync($"Items?ParentId={id}&Recursive=false&CollapseBoxSetItems=false{asUser}", ct))?["Items"].Arr()
            .Select(i => i.Str("Id")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new();
        var members = await Members();
        var add = wanted.Where(x => !members.Contains(x) && !createdWith.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();
        var remove = members.Where(x => !wanted.Contains(x)).ToList();
        foreach (var batch in add.Chunk(40))
        {
            await _api.PostAsync($"Collections/{id}/Items?Ids={string.Join(',', batch)}", null, ct);
        }

        foreach (var batch in remove.Chunk(40))
        {
            await _api.DeleteAsync($"Collections/{id}/Items?Ids={string.Join(',', batch)}", ct);
        }

        add.AddRange(createdWith); // check those too below
        if (remove.Count > 0)
        {
            await CheckRemovedAsync(remove);
        }

        if (add.Count == 0)
        {
            return (0, remove.Count, Array.Empty<string>());
        }

        // Removals can also get lost while Jellyfin is busy with the collection: check, and remove what's still there once more.
        async Task CheckRemovedAsync(List<string> removed)
        {
            var still = removed;
            foreach (var wait in new[] { 0, 2, 3, 5, 8 })
            {
                await Task.Delay(TimeSpan.FromSeconds(wait * CollectionWaitScale), ct);
                var now = await Members();
                still = removed.Where(now.Contains).ToList();
                if (still.Count == 0)
                {
                    return;
                }
            }

            foreach (var batch in still.Chunk(40))
            {
                await _api.DeleteAsync($"Collections/{id}/Items?Ids={string.Join(',', batch)}", ct);
            }
        }

        // Jellyfin may take a moment before new items show up in the collection: look a few times before calling them refused.
        async Task<List<string>> Missing(List<string> items)
        {
            var missing = items;
            foreach (var wait in new[] { 0, 2, 3, 5, 8, 12 })
            {
                await Task.Delay(TimeSpan.FromSeconds(wait * CollectionWaitScale), ct);
                var now = await Members();
                missing = items.Where(x => !now.Contains(x)).ToList();
                if (missing.Count == 0)
                {
                    break;
                }
            }

            return missing;
        }

        var notAdded = await Missing(add);

        // A new collection can lose the items it was created with (Jellyfin refreshes it right after creating it):
        // add what's missing once more, now that it exists.
        if (notAdded.Count > 0)
        {
            foreach (var batch in notAdded.Chunk(40))
            {
                await _api.PostAsync($"Collections/{id}/Items?Ids={string.Join(',', batch)}", null, ct);
            }

            notAdded = await Missing(notAdded);
        }

        return (add.Count - notAdded.Count, remove.Count, notAdded);
    }

    public Task RefreshLibraryAsync(CancellationToken ct) => _api.PostAsync("Library/Refresh", null, ct);

    public async Task<LibrarySnapshot> LoadAsync(CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(Parallel, Parallel);
        var usersTask = GetUsersAsync(ct);

        // Structure (fetched side by side)
        var seriesTask = ItemsAsync("IncludeItemTypes=Series&Fields=ProviderIds,Tags", gate, ct);
        var seasonsTask = ItemsAsync("IncludeItemTypes=Season&Fields=Tags", gate, ct);
        var episodesTask = ItemsAsync("IncludeItemTypes=Episode&excludeLocationTypes=Virtual", gate, ct);
        var moviesTask = ItemsAsync("IncludeItemTypes=Movie&Fields=ProviderIds,Tags&excludeLocationTypes=Virtual", gate, ct);
        var structure = new Task[] { seriesTask, seasonsTask, episodesTask, moviesTask };
        List<MediaUser> users;
        try
        {
            users = await usersTask;
        }
        catch
        {
            await Task.WhenAll(structure).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            throw;
        }

        var lib = new LibrarySnapshot { Users = users };

        // Per-user state: only items each user has played or partly played.
        var stateTasks = lib.Users
            .SelectMany(u => StateFilters.Select(filter => (User: u, Task: ItemsAsync($"userId={u.Id}&IncludeItemTypes=Episode,Movie&excludeLocationTypes=Virtual&EnableUserData=true&Filters={filter}", gate, ct))))
            .ToList();
        var favoriteTasks = lib.Users
            .Select(u => (User: u, Task: ItemsAsync($"userId={u.Id}&IncludeItemTypes=Series,Season,Movie&Filters=IsFavorite", gate, ct)))
            .ToList();

        // Wait for everything (even after a failure), so no request outlives this call.
        await Task.WhenAll(structure.Concat(stateTasks.Select(x => x.Task)).Concat(favoriteTasks.Select(x => x.Task)));
        var series = seriesTask.Result;
        var seasons = seasonsTask.Result;
        var episodes = episodesTask.Result;
        var movies = moviesTask.Result;

        var seasonNodes = seasons.ToDictionary(s => s.Str("Id")!, s => s);
        var showById = new Dictionary<string, ShowInfo>();
        foreach (var s in series)
        {
            var show = new ShowInfo
            {
                Id = s.Str("Id")!,
                Name = s.Str("Name") ?? "?",
                Status = s.Str("Status"),
                Tags = s.Strings("Tags"),
                ProviderIds = s.Dict("ProviderIds"),
            };
            showById[show.Id] = show;
            lib.Shows.Add(show);
        }

        foreach (var g in episodes.GroupBy(e => e.Str("SeriesId") ?? ""))
        {
            if (!showById.TryGetValue(g.Key, out var show))
            {
                continue;
            }

            // Group by season id; episodes without one fall back to their season number.
            foreach (var sg in g.GroupBy(e => e.Str("SeasonId") ?? ("num:" + (e.Int("ParentIndexNumber")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"))))
            {
                seasonNodes.TryGetValue(sg.Key, out var sn);
                var number = sn.Int("IndexNumber") ?? sg.First().Int("ParentIndexNumber");
                show.Seasons.Add(new SeasonInfo
                {
                    Id = sn.Str("Id") ?? $"{show.Id}:{sg.Key}",
                    Number = number,
                    Name = sn.Str("Name") ?? (number.HasValue ? $"Season {number}" : "Unknown season"),
                    Tags = sn.Strings("Tags"),
                    Episodes = sg
                        .Select(e => new EpisodeInfo { Id = e.Str("Id")!, Season = e.Int("ParentIndexNumber") ?? number, Number = e.Int("IndexNumber") })
                        .OrderBy(e => e.Number ?? int.MaxValue)
                        .ToList(),
                });
            }
        }

        foreach (var m in movies)
        {
            lib.Movies.Add(new MovieInfo
            {
                Id = m.Str("Id")!,
                Name = m.Str("Name") ?? "?",
                Year = m.Int("ProductionYear"),
                Tags = m.Strings("Tags"),
                ProviderIds = m.Dict("ProviderIds"),
            });
        }

        foreach (var (u, task) in favoriteTasks)
        {
            foreach (var it in await task)
            {
                lib.AddFavorite(it.Str("Id")!, u.Id);
            }
        }

        foreach (var (u, task) in stateTasks)
        {
            foreach (var it in await task)
            {
                var ud = it["UserData"];
                if (ud == null)
                {
                    continue;
                }

                var id = it.Str("Id")!;
                if (!lib.UserData.TryGetValue(id, out var byUser))
                {
                    lib.UserData[id] = byUser = new Dictionary<string, PlayState>(StringComparer.OrdinalIgnoreCase);
                }

                byUser[u.Id] = new PlayState(ud.Bool("Played"), ud.Long("PlaybackPositionTicks"), ud.Date("LastPlayedDate"));
            }
        }

        return lib;
    }

    /// <summary>All pages of an Items query: the first page tells the total, the rest are fetched side by side.</summary>
    private async Task<List<JsonNode>> ItemsAsync(string query, SemaphoreSlim gate, CancellationToken ct)
    {
        async Task<JsonNode> PageAsync(int start)
        {
            await gate.WaitAsync(ct);
            try
            {
                // CollapseBoxSetItems=false: otherwise a user's movies that are in a collection come back as the collection.
                return await _api.GetAsync($"Items?Recursive=true&CollapseBoxSetItems=false&EnableImages=false&EnableImageTypes=None&StartIndex={start}&Limit={Page}&{query}", ct) ?? new JsonObject();
            }
            finally
            {
                gate.Release();
            }
        }

        var first = await PageAsync(0);
        var all = first.Arr("Items").ToList();
        var total = first.Int("TotalRecordCount") ?? 0;
        if (all.Count < Page || all.Count >= total)
        {
            return all;
        }

        var rest = await Task.WhenAll(Enumerable.Range(1, (total - 1) / Page).Select(i => PageAsync(i * Page)));
        foreach (var page in rest)
        {
            all.AddRange(page.Arr("Items"));
        }

        return all;
    }
}
