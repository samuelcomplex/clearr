namespace Clearr.Core;

public enum CleanupMode
{
    Off = 0,
    DryRun = 1,
    Delete = 2
}

/// <summary>What a cleanup covers: shows (seasons and whole shows), movies, or both.</summary>
[Flags]
public enum CleanupScope
{
    Shows = 1,
    Movies = 2,
    All = Shows | Movies
}

public static class CleanupScopes
{
    /// <summary>"shows", "movies", or anything else (including nothing) for both.</summary>
    public static CleanupScope Parse(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "shows" => CleanupScope.Shows,
        "movies" => CleanupScope.Movies,
        _ => CleanupScope.All,
    };
}

public class ConnectionSettings
{
    public string Url { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey);
}

public class NotificationSettings
{
    /// <summary>Full ntfy topic URL, e.g. https://ntfy.sh/my-clearr.</summary>
    public string NtfyUrl { get; set; } = "";

    /// <summary>ntfy access token, or user:password. Optional.</summary>
    public string NtfyToken { get; set; } = "";

    public string DiscordWebhookUrl { get; set; } = "";

    /// <summary>Any URL; gets a JSON POST.</summary>
    public string WebhookUrl { get; set; } = "";

    /// <summary>Language of the messages ("en", "sv" …). Empty = the Language setting (app) or the server's display language (plugin).</summary>
    public string Language { get; set; } = "";

    /// <summary>Also send a message after scheduled dry runs that found something.</summary>
    public bool IncludeDryRuns { get; set; }

    public bool AnyTarget => !string.IsNullOrWhiteSpace(NtfyUrl) || !string.IsNullOrWhiteSpace(DiscordWebhookUrl) || !string.IsNullOrWhiteSpace(WebhookUrl);
}

public class HttpsSettings
{
    public bool Enabled { get; set; }

    /// <summary>Port inside the container for HTTPS (HTTP stays on 8585).</summary>
    public int Port { get; set; } = 8586;

    /// <summary>.pfx/.p12, or a PEM certificate (.crt/.pem). Empty = self-signed certificate made by Clearr.</summary>
    public string CertificatePath { get; set; } = "";

    /// <summary>PEM private key (.key/.pem). Not needed for .pfx or when the PEM file also holds the key.</summary>
    public string KeyPath { get; set; } = "";

    /// <summary>Password for a .pfx (or an encrypted PEM key).</summary>
    public string CertificatePassword { get; set; } = "";
}

public class ClearrSettings
{
    /// <summary>Bump when the settings format changes, and add a step to <see cref="Storage.SettingsMigrations"/>.</summary>
    public const int CurrentSchema = 2;

    /// <summary>Format version of the saved file (0 = written before versioning existed).</summary>
    public int SchemaVersion { get; set; } = CurrentSchema;

    // ---- Connections ----
    public ConnectionSettings Jellyfin { get; set; } = new();
    public ConnectionSettings Sonarr { get; set; } = new();
    public ConnectionSettings Radarr { get; set; } = new();

    // ---- Cleanup ----
    /// <summary>Shows (seasons and whole shows): Off, Dry run or Delete.</summary>
    public CleanupMode ShowsMode { get; set; } = CleanupMode.DryRun;

    /// <summary>Movies: Off, Dry run or Delete.</summary>
    public CleanupMode MoviesMode { get; set; } = CleanupMode.DryRun;

    public bool DeleteSeasons { get; set; } = true;
    public bool DeleteShows { get; set; } = true;
    public bool RequireEndedForShowDelete { get; set; } = true;
    public bool ProtectLatestSeasonOfContinuing { get; set; } = true;
    public bool IncludeSpecials { get; set; }
    public int GraceDays { get; set; } = 7;
    public int MaxDeleteGbPerRun { get; set; } = 50;

    /// <summary>0 = off. Otherwise only remove while a drive has less free space than this, longest-finished first.</summary>
    public int FreeSpaceTargetGb { get; set; }
    /// <summary>One or more tags, comma-separated ("keep, 4k"). The first is the one Keep buttons add in Sonarr/Radarr.</summary>
    public string KeepTag { get; set; } = "keep";

    /// <summary>The Keep tags, trimmed, without empty ones.</summary>
    public List<string> KeepTags() => (KeepTag ?? "").Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The first of <see cref="KeepTag"/>, or "" when none is set.</summary>
    public string PrimaryKeepTag() => KeepTags().FirstOrDefault() ?? "";

    /// <summary>The first of the item's tags that is a Keep tag, or null.</summary>
    public string? MatchKeepTag(IEnumerable<string> tags)
    {
        var keep = KeepTags();
        return tags.FirstOrDefault(t => keep.Any(k => string.Equals(k, t?.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Anything a tracked user marked as a favourite in Jellyfin (show, season or movie) is never removed.</summary>
    public bool KeepFavorites { get; set; } = true;
    /// <summary>App only: local time of day for the daily shows run, "HH:mm".</summary>
    public string ShowsScheduleTime { get; set; } = "04:00";

    /// <summary>App only: local time of day for the daily movies run, "HH:mm".</summary>
    public string MoviesScheduleTime { get; set; } = "04:30";
    public bool RefreshJellyfinAfterCleanup { get; set; } = true;

    /// <summary>UI language: "" follows the browser, otherwise a code such as "en" or "sv".</summary>
    public string Language { get; set; } = "";

    /// <summary>App only: also write Debug-level detail (every decision) to the log files.</summary>
    public bool DebugLogging { get; set; }

    /// <summary>
    /// Plugin only: items Sonarr/Radarr don't manage may be deleted directly through Jellyfin.
    /// Ignored by the Clearr app, which only ever removes through Sonarr/Radarr.
    /// </summary>
    public bool AllowDirectDelete { get; set; }

    // ---- Flags ----
    public int InactiveDays { get; set; } = 30;
    public int SampledMaxEpisodes { get; set; } = 3;
    public bool AbandonedUsersBlockCleanup { get; set; } = true;

    // ---- Users ----
    public List<string> ExcludedUserIds { get; set; } = new();

    // ---- Root folders left out of cleanup (Sonarr/Radarr paths) ----
    public List<string> ExcludedRootFolders { get; set; } = new();

    /// <summary>Ask for confirmation before Let go.</summary>
    public bool ConfirmLetGo { get; set; } = true;

    /// <summary>Shows and movies let go from a kept root folder: the folder doesn't keep these (anything else still can).</summary>
    public List<string> RootFolderExceptions { get; set; } = new();

    // ---- Seerr (optional): removed shows and movies are removed there too ----
    public ConnectionSettings Seerr { get; set; } = new();

    /// <summary>Sonarr tag for daily shows (news, talk shows): removed episode by episode. Empty = off.</summary>
    public string DailyTag { get; set; } = "";

    // ---- Leaving soon collection in Jellyfin ----
    public bool LeavingSoonCollection { get; set; }

    public string LeavingSoonName { get; set; } = "Leaving soon";

    /// <summary>With Seerr: never remove something until whoever requested it has finished it.</summary>
    public bool WaitForRequester { get; set; }

    // ---- Notifications ----
    public NotificationSettings Notifications { get; set; } = new();

    // ---- HTTPS ----
    public HttpsSettings Https { get; set; } = new();

    // ---- Security ----
    /// <summary>PBKDF2 hash of the UI password; empty = no password.</summary>
    public string PasswordHash { get; set; } = "";

    public CleanupMode ModeFor(CleanupScope kind) => kind == CleanupScope.Movies ? MoviesMode : ShowsMode;

    /// <summary>Sets the same mode for shows and movies.</summary>
    public void SetModes(CleanupMode mode)
    {
        ShowsMode = mode;
        MoviesMode = mode;
    }
}
