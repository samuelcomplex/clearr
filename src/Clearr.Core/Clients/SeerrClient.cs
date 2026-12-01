using System.Globalization;
using Clearr.Core;

namespace Clearr.Clients;

/// <summary>Jellyseerr / Overseerr / Seerr (same API). Used to mark removed shows and movies as no longer available.</summary>
public class SeerrClient
{
    private readonly HttpApi _api;

    public SeerrClient(HttpClient http, ConnectionSettings c, Microsoft.Extensions.Logging.ILogger? log = null)
    {
        var key = c.ApiKey.Trim();
        _api = new HttpApi(http, "Seerr", c.Url, r => r.Headers.TryAddWithoutValidation("X-Api-Key", key), log);
    }

    public async Task<string> TestAsync(CancellationToken ct)
    {
        await _api.GetAsync("api/v1/settings/main", ct); // needs the admin API key
        var s = await _api.GetAsync("api/v1/status", ct);
        return $"Connected to Seerr {s.Str("version")}";
    }

    public sealed record Request(string Type, int? Tmdb, int? Tvdb, List<int> Seasons, string? JellyfinUserId, List<string> Names, DateTime? At);

    /// <summary>Every request that wasn't declined, all pages.</summary>
    public async Task<List<Request>> RequestsAsync(CancellationToken ct)
    {
        const int Take = 100;
        var list = new List<Request>();
        for (var skip = 0; ; skip += Take)
        {
            var page = await _api.GetAsync($"api/v1/request?take={Take}&skip={skip.ToString(CultureInfo.InvariantCulture)}&filter=all&sort=added", ct);
            var results = page?["results"].Arr().ToList() ?? new();
            foreach (var r in results)
            {
                if (r.Int("status") == 3)
                {
                    continue; // declined
                }

                var by = r?["requestedBy"];
                var names = new[] { by.Str("jellyfinUsername"), by.Str("username"), by.Str("displayName") }
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                list.Add(new Request(
                    r.Str("type") ?? r?["media"].Str("mediaType") ?? "",
                    r?["media"].Int("tmdbId"),
                    r?["media"].Int("tvdbId"),
                    r?["seasons"].Arr().Select(x => x.Int("seasonNumber")).OfType<int>().ToList() ?? new(),
                    by.Str("jellyfinUserId"),
                    names,
                    DateTime.TryParse(r.Str("createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null));
            }

            var total = page?["pageInfo"].Int("results") ?? 0;
            if (results.Count < Take || skip + Take >= total)
            {
                return list;
            }
        }
    }

    /// <summary>Removes a movie ("movie") or show ("tv") by its TMDB id. False when Seerr doesn't know it.</summary>
    public async Task<bool> RemoveAsync(string kind, int tmdbId, CancellationToken ct)
    {
        System.Text.Json.Nodes.JsonNode? details;
        try
        {
            details = await _api.GetAsync($"api/v1/{kind}/{tmdbId.ToString(CultureInfo.InvariantCulture)}", ct);
        }
        catch (ApiException ex) when (ex.Status == 404)
        {
            return false;
        }

        if (details?["mediaInfo"].Int("id") is not int mediaId)
        {
            return false;
        }

        await _api.DeleteAsync($"api/v1/media/{mediaId.ToString(CultureInfo.InvariantCulture)}", ct);
        return true;
    }
}
