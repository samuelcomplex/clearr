using System.Globalization;
using Clearr.Core;
using Clearr.Storage;

namespace Clearr.Api;

/// <summary>
/// Runs the daily cleanups at their configured local times (container TZ):
/// one for shows and one for movies, each in its own mode.
/// </summary>
public class Scheduler : BackgroundService
{
    private static readonly string[] TimeFormats = { @"hh\:mm", @"h\:mm" };
    private static readonly CleanupScope[] Kinds = { CleanupScope.Shows, CleanupScope.Movies };
    private readonly ClearrEngine _clearr;
    private readonly SettingsStore _settings;
    private readonly ILogger<Scheduler> _log;
    private readonly Dictionary<CleanupScope, DateOnly> _lastRun = new();

    // A run that failed because a server couldn't be reached is tried again: when, and how many retries so far.
    private readonly Dictionary<CleanupScope, (DateTime At, int Attempt)> _retry = new();
    private readonly BackupStore? _backups;

    public Scheduler(ClearrEngine clearr, SettingsStore settings, ILogger<Scheduler> log, BackupStore? backups = null)
    {
        _clearr = clearr;
        _settings = settings;
        _log = log;
        _backups = backups;

        // Started after today's run time: that kind's first run is tomorrow (no surprise cleanup on startup).
        var s = settings.Get();
        var today = DateOnly.FromDateTime(DateTime.Now);
        foreach (var kind in Kinds)
        {
            _lastRun[kind] = DateTime.Now.TimeOfDay >= ParseTime(TimeFor(s, kind)) ? today : today.AddDays(-1);
        }

        LogNextRuns(s);
    }

    /// <summary>The local time (replaceable in tests).</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;

    public DateTime? LastRunAt { get; private set; }

    public Msg? LastRunSummary { get; private set; }

    public static string TimeFor(ClearrSettings s, CleanupScope kind) => kind == CleanupScope.Movies ? s.MoviesScheduleTime : s.ShowsScheduleTime;

    /// <summary>When this kind runs next, or null when its mode is Off.</summary>
    public DateTime? NextRun(ClearrSettings s, CleanupScope kind)
    {
        if (s.ModeFor(kind) == CleanupMode.Off)
        {
            return null;
        }

        var now = Clock();
        var today = now.Date.Add(ParseTime(TimeFor(s, kind)));
        return now < today && _lastRun[kind] < DateOnly.FromDateTime(now) ? today : today.AddDays(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One check: the weekly backup, then each kind's scheduled run and retry, when due.</summary>
    public async Task TickAsync(CancellationToken stop)
    {
        WeeklyBackup();
        foreach (var kind in Kinds)
        {
            await RunIfDueAsync(kind, stop);
            await RetryIfDueAsync(kind, stop);
        }
    }

    private void WeeklyBackup()
    {
        try
        {
            if (_backups?.CreateIfDue(TimeSpan.FromDays(7)) == true)
            {
                _log.LogInformation("Weekly backup made");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Weekly backup failed: {Message}", ex.Message);
        }
    }

    private async Task RunIfDueAsync(CleanupScope kind, CancellationToken stop)
    {
        var s = _settings.Get();
        var now = Clock();
        if (DateOnly.FromDateTime(now) <= _lastRun[kind] || now.TimeOfDay < ParseTime(TimeFor(s, kind)))
        {
            return;
        }

        _lastRun[kind] = DateOnly.FromDateTime(now);
        _retry.Remove(kind);
        await RunAsync(kind, s, attempt: 0, stop);
    }

    private async Task RetryIfDueAsync(CleanupScope kind, CancellationToken stop)
    {
        if (!_retry.TryGetValue(kind, out var retry) || Clock() < retry.At)
        {
            return;
        }

        _retry.Remove(kind);
        await RunAsync(kind, _settings.Get(), retry.Attempt, stop);
    }

    private async Task RunAsync(CleanupScope kind, ClearrSettings s, int attempt, CancellationToken stop)
    {
        var mode = s.ModeFor(kind);
        var name = kind == CleanupScope.Movies ? "Movies" : "Shows";
        if (ClearrEngine.ScheduledDryRun(mode) is not bool dry || !s.Jellyfin.IsConfigured)
        {
            _log.LogDebug("Scheduled {Kind} cleanup skipped: {Why}", name, s.Jellyfin.IsConfigured ? $"mode is {mode}" : "Jellyfin isn't set up");
            return;
        }

        try
        {
            if (attempt == 0)
            {
                _log.LogInformation("Scheduled {Kind} cleanup ({Mode})", name, mode);
            }
            else
            {
                _log.LogInformation("Scheduled {Kind} cleanup ({Mode}), retry {Retry} of {Max}", name, mode, attempt, ClearrEngine.MaxRetries);
            }

            var r = await _clearr.CleanupAsync(dryRun: dry, record: true, stop, kind);
            LastRunAt = DateTime.UtcNow;
            LastRunSummary = new Msg($"run.{name.ToLowerInvariant()}{(r.DryRun ? "Dry" : "Cleanup")}", new()
            {
                ["items"] = r.Actions.Count(a => a.Action is "Deleted" or "WouldDelete"),
                ["gb"] = Math.Round(r.TotalBytes / 1073741824.0, 1),
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LastRunAt = DateTime.UtcNow;
            LastRunSummary = new Msg($"run.{name.ToLowerInvariant()}Failed", new() { ["error"] = ex.Message });
            var at = Clock() + ClearrEngine.RetryDelay;
            if (ClearrEngine.IsUnreachable(ex) && attempt < ClearrEngine.MaxRetries && at < NextRun(_settings.Get(), kind))
            {
                // A server is probably restarting: try again in a while instead of waiting for tomorrow.
                _retry[kind] = (at, attempt + 1);
                _log.LogWarning("Scheduled {Kind} cleanup failed: {Message}. Trying again at {At:HH:mm} ({Retry} of {Max} retries)", name, ex.Message, at, attempt + 1, ClearrEngine.MaxRetries);
            }
            else if (ClearrEngine.IsUnreachable(ex))
            {
                _log.LogWarning("Scheduled {Kind} cleanup failed: {Message}. No more retries; next try at the next scheduled run", name, ex.Message);
            }
            else
            {
                _log.LogError(ex, "Scheduled {Kind} cleanup failed", name);
            }
        }

        LogNextRuns(_settings.Get());
    }

    private void LogNextRuns(ClearrSettings s)
    {
        if (!_log.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        foreach (var kind in Kinds)
        {
            var next = NextRun(s, kind);
            _log.LogDebug("Next {Kind} cleanup: {When}", kind == CleanupScope.Movies ? "movies" : "shows", next is DateTime n ? $"{n:yyyy-MM-dd HH:mm} ({s.ModeFor(kind)})" : "none (mode is Off)");
        }
    }

    private static TimeSpan ParseTime(string? hhmm) =>
        TimeSpan.TryParseExact(hhmm ?? "", TimeFormats, CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.FromHours(4);
}
