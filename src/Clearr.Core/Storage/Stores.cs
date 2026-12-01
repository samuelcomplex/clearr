using System.Text.Json;
using System.Text.Json.Serialization;
using Clearr.Core;

namespace Clearr.Storage;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };
}

/// <summary>Where Clearr keeps its files: $CLEARR_CONFIG_DIR, else /config, else ./config.</summary>
public class ConfigPaths
{
    public ConfigPaths()
    {
        var env = Environment.GetEnvironmentVariable("CLEARR_CONFIG_DIR");
        Root = !string.IsNullOrWhiteSpace(env) ? env : Directory.Exists("/config") ? "/config" : Path.Combine(AppContext.BaseDirectory, "config");
        Directory.CreateDirectory(Root);
    }

    public ConfigPaths(string root)
    {
        Root = root;
        Directory.CreateDirectory(Root);
    }

    /// <summary>Files holding API keys, the password hash or session secrets.</summary>
    public static readonly string[] SecretFiles = { "settings.json", "api.key", "session.key", "clearr-selfsigned.pfx" };

    public void RestrictSecrets()
    {
        foreach (var f in SecretFiles)
        {
            SecureFile.Restrict(File(f));
        }
    }

    public string Root { get; }

    public string File(string name) => Path.Combine(Root, name);
}

/// <summary>Writes files only Clearr's own user can read (they hold API keys and secrets).</summary>
public static class SecureFile
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void WriteAllText(string path, string content) => WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(content));

    public static void WriteAllBytes(string path, byte[] content)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnly;
        }

        using (var f = new FileStream(path, options))
        {
            f.Write(content);
        }

        Restrict(path);
    }

    /// <summary>Tightens a file written before this existed (older versions used the default 644).</summary>
    public static void Restrict(string path)
    {
        if (!OperatingSystem.IsWindows() && System.IO.File.Exists(path) && System.IO.File.GetUnixFileMode(path) != OwnerOnly)
        {
            System.IO.File.SetUnixFileMode(path, OwnerOnly);
        }
    }
}

internal static class AtomicFile
{
    public static void Write(string path, string content)
    {
        var tmp = path + ".tmp";
        SecureFile.WriteAllText(tmp, content);
        System.IO.File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>
/// Upgrades settings saved by older versions, one step at a time.
/// To change the format: bump <see cref="ClearrSettings.CurrentSchema"/> and add the step that turns version N-1 into N.
/// </summary>
public static class SettingsMigrations
{
    private static readonly Dictionary<int, Action<System.Text.Json.Nodes.JsonObject>> Steps = new()
    {
        // 0 -> 1: versioning introduced; the format itself didn't change.
        [1] = _ => { },

        // 1 -> 2: one cleanup mode and schedule became separate ones for shows and movies.
        // "Remove finished movies" off meant movies were never cleared: that's now the movies mode Off.
        [2] = json =>
        {
            var mode = json["mode"]?.GetValue<string>() ?? nameof(CleanupMode.DryRun);
            var movies = json["deleteMovies"]?.GetValue<bool>() ?? true;
            var time = json["scheduleTime"]?.GetValue<string>() ?? "04:00";
            json["showsMode"] = mode;
            json["moviesMode"] = movies ? mode : nameof(CleanupMode.Off);
            json["showsScheduleTime"] = time;
            json["moviesScheduleTime"] = time;
            json.Remove("mode");
            json.Remove("deleteMovies");
            json.Remove("scheduleTime");
        },
    };

    /// <summary>Reads settings saved by any version (a file or a backup) as the current format.</summary>
    public static ClearrSettings ToCurrent(System.Text.Json.Nodes.JsonObject json)
    {
        var version = json.TryGetPropertyValue("schemaVersion", out var v) && v is not null ? v.GetValue<int>() : 0;
        if (version < ClearrSettings.CurrentSchema)
        {
            Upgrade(json, version);
        }

        return json.Deserialize<ClearrSettings>(Json.Options) ?? new();
    }

    public static void Upgrade(System.Text.Json.Nodes.JsonObject json, int from)
    {
        for (var v = from + 1; v <= ClearrSettings.CurrentSchema; v++)
        {
            Steps[v](json);
            json["schemaVersion"] = v;
        }
    }
}

public class SettingsStore
{
    private readonly object _lock = new();
    private readonly ConfigPaths _paths;
    private readonly string _path;
    private ClearrSettings? _cached;

    public SettingsStore(ConfigPaths paths)
    {
        _paths = paths;
        _path = paths.File("settings.json");
    }

    /// <summary>Something worth telling the user about the last load (an upgrade, a broken file).</summary>
    public Msg? Notice { get; private set; }

    public ClearrSettings Get()
    {
        lock (_lock)
        {
            _cached ??= Load();
            return Clone(_cached);
        }
    }

    public void Save(ClearrSettings s)
    {
        lock (_lock)
        {
            s.SchemaVersion = ClearrSettings.CurrentSchema;
            AtomicFile.Write(_path, JsonSerializer.Serialize(s, Json.Options));
            _cached = Clone(s);
        }
    }

    private ClearrSettings Load()
    {
        if (!System.IO.File.Exists(_path))
        {
            return new ClearrSettings();
        }

        var text = System.IO.File.ReadAllText(_path);
        System.Text.Json.Nodes.JsonObject json;
        try
        {
            json = System.Text.Json.Nodes.JsonNode.Parse(text) as System.Text.Json.Nodes.JsonObject ?? throw new JsonException("not a JSON object");
        }
        catch (JsonException ex)
        {
            // Never crash-loop on a damaged file: keep it for inspection and start from the (safe, Dry run) defaults.
            var broken = _paths.File($"settings.broken-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
            System.IO.File.Move(_path, broken);
            SecureFile.Restrict(broken);
            Notice = new Msg("notice.broken", new() { ["error"] = ex.Message, ["file"] = Path.GetFileName(broken) });
            return new ClearrSettings();
        }

        var version = json.TryGetPropertyValue("schemaVersion", out var v) && v is not null ? v.GetValue<int>() : 0;
        if (version < ClearrSettings.CurrentSchema)
        {
            var backup = _paths.File($"settings.v{version}.bak.json");
            if (!System.IO.File.Exists(backup))
            {
                SecureFile.WriteAllText(backup, text);
            }

            SettingsMigrations.Upgrade(json, version);
            var upgraded = json.Deserialize<ClearrSettings>(Json.Options) ?? new();
            AtomicFile.Write(_path, JsonSerializer.Serialize(upgraded, Json.Options));
            Notice = new Msg("notice.upgraded", new() { ["from"] = version, ["to"] = ClearrSettings.CurrentSchema, ["file"] = Path.GetFileName(backup) });
            return upgraded;
        }

        if (version > ClearrSettings.CurrentSchema)
        {
            // Written by a newer Clearr (downgrade): keep a copy, since saving here would drop the newer fields.
            var backup = _paths.File($"settings.v{version}.bak.json");
            if (!System.IO.File.Exists(backup))
            {
                SecureFile.WriteAllText(backup, text);
            }

            Notice = new Msg("notice.newer", new() { ["version"] = version, ["file"] = Path.GetFileName(backup) });
        }

        return json.Deserialize<ClearrSettings>(Json.Options) ?? new();
    }

    private static ClearrSettings Clone(ClearrSettings s) =>
        JsonSerializer.Deserialize<ClearrSettings>(JsonSerializer.Serialize(s, Json.Options), Json.Options)!;
}

/// <summary>Items (show, season or movie ids) marked Keep in Clearr.</summary>
public class KeepStore : IKeepStore
{
    private readonly object _lock = new();
    private readonly string _path;
    private HashSet<string>? _ids;

    public KeepStore(ConfigPaths paths) => _path = paths.File("keep.json");

    public bool Contains(string id)
    {
        lock (_lock)
        {
            return Load().Contains(id);
        }
    }

    public List<string> All()
    {
        lock (_lock)
        {
            return Load().OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
    }

    public void ReplaceAll(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            _ids = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            AtomicFile.Write(_path, JsonSerializer.Serialize(_ids.OrderBy(x => x).ToList(), Json.Options));
        }
    }

    public void Set(string id, bool keep)
    {
        lock (_lock)
        {
            var ids = Load();
            if (keep ? ids.Add(id) : ids.Remove(id))
            {
                AtomicFile.Write(_path, JsonSerializer.Serialize(ids.OrderBy(x => x).ToList(), Json.Options));
            }
        }
    }

    private HashSet<string> Load()
    {
        if (_ids == null)
        {
            _ids = System.IO.File.Exists(_path)
                ? new HashSet<string>(JsonSerializer.Deserialize<List<string>>(System.IO.File.ReadAllText(_path), Json.Options) ?? new(), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return _ids;
    }
}

public class HistoryStore : IHistoryStore
{
    private const int MaxEntries = 2000;
    private readonly object _lock = new();
    private readonly string _path;

    public HistoryStore(ConfigPaths paths) => _path = paths.File("history.json");

    public List<HistoryEntry> GetAll()
    {
        lock (_lock)
        {
            return Load();
        }
    }

    public void Add(IEnumerable<HistoryEntry> entries)
    {
        lock (_lock)
        {
            var list = Load();
            list.InsertRange(0, entries);
            if (list.Count > MaxEntries)
            {
                list = list.Take(MaxEntries).ToList();
            }

            AtomicFile.Write(_path, JsonSerializer.Serialize(list, Json.Options));
        }
    }

    private List<HistoryEntry> Load() =>
        System.IO.File.Exists(_path)
            ? JsonSerializer.Deserialize<List<HistoryEntry>>(System.IO.File.ReadAllText(_path), Json.Options) ?? new()
            : new();
}

/// <summary>A problem worth showing in the UI (not just the log). Repeats of the same problem bump its count and time.</summary>
public class Problem
{
    public DateTime At { get; set; }

    public DateTime FirstAt { get; set; }

    public int Count { get; set; } = 1;

    public Msg Message { get; set; } = Msg.Text("");
}

/// <summary>The latest problems, kept in problems.json until dismissed.</summary>
public class ProblemStore
{
    private const int MaxEntries = 30;
    private readonly object _lock = new();
    private readonly string _path;
    private List<Problem>? _list;

    public ProblemStore(ConfigPaths paths) => _path = paths.File("problems.json");

    public void Add(Msg message, DateTime? at = null)
    {
        var now = at ?? DateTime.UtcNow;
        lock (_lock)
        {
            var list = Load();
            var key = Key(message);
            var same = list.FirstOrDefault(p => Key(p.Message) == key);
            if (same != null)
            {
                same.Count++;
                same.At = now;
                list.Remove(same);
                list.Insert(0, same);
            }
            else
            {
                list.Insert(0, new Problem { At = now, FirstAt = now, Message = message });
            }

            if (list.Count > MaxEntries)
            {
                list.RemoveRange(MaxEntries, list.Count - MaxEntries);
            }

            Save(list);
        }
    }

    public List<Problem> All()
    {
        lock (_lock)
        {
            return Load().ToList();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Save(new());
        }
    }

    private static string Key(Msg m) => JsonSerializer.Serialize(m, Json.Options);

    private void Save(List<Problem> list)
    {
        _list = list;
        AtomicFile.Write(_path, JsonSerializer.Serialize(list, Json.Options));
    }

    private List<Problem> Load()
    {
        if (_list != null)
        {
            return _list;
        }

        try
        {
            _list = System.IO.File.Exists(_path) ? JsonSerializer.Deserialize<List<Problem>>(System.IO.File.ReadAllText(_path), Json.Options) ?? new() : new();
        }
        catch (JsonException)
        {
            _list = new();
        }

        return _list;
    }
}

/// <summary>
/// One file with everything worth moving to another server: settings (including the Sonarr/Radarr/Jellyfin API keys)
/// and the keep list. The UI password is left out on purpose; set it again after restoring.
/// </summary>
public static class Backup
{
    public const string Marker = "clearrBackup";

    public static System.Text.Json.Nodes.JsonObject Create(SettingsStore settings, KeepStore keep, string version)
    {
        var s = settings.Get();
        s.PasswordHash = "";
        return new System.Text.Json.Nodes.JsonObject
        {
            [Marker] = 1,
            ["exportedAt"] = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            ["clearrVersion"] = version,
            ["settings"] = JsonSerializer.SerializeToNode(s, Json.Options),
            ["keep"] = JsonSerializer.SerializeToNode(keep.All(), Json.Options),
        };
    }

    /// <summary>Restores a backup. Returns null on success, or what's wrong with the file. The current password is kept.</summary>
    public static string? Restore(System.Text.Json.Nodes.JsonNode? body, SettingsStore settings, KeepStore keep, Action<ClearrSettings>? adjust = null)
    {
        if (body is not System.Text.Json.Nodes.JsonObject o || o[Marker] is null || o["settings"] is not System.Text.Json.Nodes.JsonObject s)
        {
            return "This isn't a Clearr backup file.";
        }

        var restored = SettingsMigrations.ToCurrent((System.Text.Json.Nodes.JsonObject)s.DeepClone());
        restored.PasswordHash = settings.Get().PasswordHash;
        adjust?.Invoke(restored);
        if (Clearr.Core.SettingsRules.Normalize(restored) is string problem)
        {
            return problem;
        }

        settings.Save(restored);
        if (o["keep"] is System.Text.Json.Nodes.JsonArray k)
        {
            keep.ReplaceAll(k.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrWhiteSpace(x))!);
        }

        return null;
    }
}

/// <summary>A stored backup: when it was made and why (manual, scheduled, before-restore, before-reset).</summary>
public sealed record BackupInfo(string Name, string Kind, DateTime Created, long Size);

/// <summary>
/// Backups kept on the server in &lt;config&gt;/backups, like Sonarr's: one JSON file each (settings and the keep list,
/// the same file as Download backup). Made by hand, weekly, and automatically before a restore or a reset.
/// </summary>
public class BackupStore
{
    public const int KeepPerKind = 10;
    private static readonly string[] Kinds = { "manual", "scheduled", "before-restore", "before-reset" };
    private static readonly System.Text.RegularExpressions.Regex NamePattern =
        new(@"^clearr_backup_(manual|scheduled|before-restore|before-reset)_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(_\d+)?\.json$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private readonly string _dir;
    private readonly SettingsStore _settings;
    private readonly KeepStore _keep;
    private readonly string _version;

    public BackupStore(ConfigPaths paths, SettingsStore settings, KeepStore keep, string version)
    {
        _dir = Path.Combine(paths.Root, "backups");
        _settings = settings;
        _keep = keep;
        _version = version;
    }

    public static bool IsValidName(string? name) => name != null && NamePattern.IsMatch(name);

    public BackupInfo Create(string kind, DateTime? now = null)
    {
        if (!Kinds.Contains(kind))
        {
            throw new ArgumentException("Unknown backup kind " + kind);
        }

        lock (_lock)
        {
            Directory.CreateDirectory(_dir);
            var at = now ?? DateTime.UtcNow;
            var stem = $"clearr_backup_{kind}_{at.ToString("yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture)}";
            var name = stem + ".json";
            for (var i = 2; System.IO.File.Exists(Path.Combine(_dir, name)); i++)
            {
                name = $"{stem}_{i}.json";
            }

            AtomicFile.Write(Path.Combine(_dir, name), Backup.Create(_settings, _keep, _version).ToJsonString(Json.Options));
            Prune(kind);
            return List().First(b => b.Name == name);
        }
    }

    /// <summary>Makes a scheduled backup when the newest one is older than <paramref name="every"/>. True when it made one.</summary>
    public bool CreateIfDue(TimeSpan every, DateTime? now = null)
    {
        var at = now ?? DateTime.UtcNow;
        var last = List().Where(b => b.Kind == "scheduled").Select(b => (DateTime?)b.Created).Max();
        if (last != null && at - last.Value < every)
        {
            return false;
        }

        Create("scheduled", at);
        return true;
    }

    public List<BackupInfo> List()
    {
        if (!Directory.Exists(_dir))
        {
            return new();
        }

        return Directory.GetFiles(_dir, "clearr_backup_*.json")
            .Select(Path.GetFileName)
            .Where(IsValidName)
            .Select(n => Info(n!))
            .OrderByDescending(b => b.Created)
            .ThenByDescending(b => b.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The file's content, or null when there's no such backup.</summary>
    public string? Read(string name) =>
        IsValidName(name) && System.IO.File.Exists(Path.Combine(_dir, name)) ? System.IO.File.ReadAllText(Path.Combine(_dir, name)) : null;

    public bool Delete(string name)
    {
        if (!IsValidName(name) || !System.IO.File.Exists(Path.Combine(_dir, name)))
        {
            return false;
        }

        System.IO.File.Delete(Path.Combine(_dir, name));
        return true;
    }

    private BackupInfo Info(string name)
    {
        var parts = name["clearr_backup_".Length..^".json".Length];
        var kind = Kinds.OrderByDescending(k => k.Length).First(k => parts.StartsWith(k + "_", StringComparison.Ordinal));
        var stamp = parts[(kind.Length + 1)..];
        if (stamp.Length > 19)
        {
            stamp = stamp[..19];
        }

        var created = DateTime.ParseExact(stamp, "yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        return new BackupInfo(name, kind, created, new FileInfo(Path.Combine(_dir, name)).Length);
    }

    private void Prune(string kind)
    {
        foreach (var old in List().Where(b => b.Kind == kind).Skip(KeepPerKind))
        {
            System.IO.File.Delete(Path.Combine(_dir, old.Name));
        }
    }
}
