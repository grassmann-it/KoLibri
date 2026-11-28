using System.Text.Json;
using KoLibri.Core.Basis;

namespace KoLibri.Core.Spiel;

/// <summary>
/// Remembers which once-per-day actions (for example the Day Shortener from
/// the pile of burning leaves) were already submitted today for an account.
/// The day rolls over at 03:30 UTC (20:30 Arizona). State lives in
/// a small JSON file so CLI, MCP and Desktop agree.
/// </summary>
public sealed class DailyDoneStore
{
    public const string DayShortener = "day-shortener";
    public const string BaconMachine = "bacon-machine";
    public const string CampfireLeaf = "campfire-leaf";
    public const string HermitClovers = "hermit-clovers";
    public static string MemeBuy(string itemName) => "meme-buy:" + itemName.ToLowerInvariant();

    private readonly string? _path;
    private readonly Dictionary<string, string> _memory = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _actionGates = new();
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public DailyDoneStore(string? path = null, TimeProvider? clock = null)
        : this(path, clock, inMemory: false) { }

    internal DailyDoneStore(string? path, TimeProvider? clock, bool inMemory)
    {
        _clock = clock ?? TimeProvider.System;
        _path = inMemory ? null : path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoLibri", "daily-done.json");
    }

    /// <summary>The KoL day an instant belongs to (rollover shifted to midnight).</summary>
    public static string KolDay(DateTimeOffset now)
        => now.UtcDateTime.AddMinutes(-210).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The marker key for one player: the role plus the player id (or name) the status page reported,
    /// so a role that is switched to another character does not inherit the old character's markers.
    /// Without any identity the role alone is used.</summary>
    public static string AccountKey(AccountRole role, KoLStatusSnapshot? status)
    {
        var identity = status?.PlayerId is { Length: > 0 } id ? id : status?.PlayerName;
        return string.IsNullOrWhiteSpace(identity) ? role.ToString() : $"{role}:{identity.Trim()}";
    }

    public bool IsDone(string account, string action)
    {
        var key = Key(account, action);
        lock (_gate) return Transact(map => map.TryGetValue(key, out var day) && day == KolDay(_clock.GetUtcNow()));
    }

    public void MarkDone(string account, string action)
    {
        var key = Key(account, action);
        lock (_gate)
            Transact(map =>
            {
                var today = KolDay(_clock.GetUtcNow());
                foreach (var stale in map.Where(kv => kv.Value != today).Select(kv => kv.Key).ToList())
                    map.Remove(stale);
                map[key] = today;
                return true;
            }, shouldWrite: changed => changed);
    }

    internal bool Resolve(string account, string pending, string? confirmed)
    {
        var key = Key(account, pending);
        lock (_gate)
            return Transact(map =>
            {
                var today = KolDay(_clock.GetUtcNow());
                if (map.GetValueOrDefault(key) != today) return false;
                if (confirmed is not null) map[Key(account, confirmed)] = today;
                map.Remove(key);
                return true;
            }, shouldWrite: changed => changed);
    }

    /// <summary>Actions marked done today for an account (for the KoLibri facade's DailyMarkers).</summary>
    internal IReadOnlyList<string> DoneToday(string account)
    {
        var prefix = account.ToLowerInvariant() + "|";
        lock (_gate)
            return Transact(map =>
            {
                var today = KolDay(_clock.GetUtcNow());
                return (IReadOnlyList<string>)map
                    .Where(kv => kv.Value == today && kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(kv => kv.Key[prefix.Length..]).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            });
    }

    internal DateTimeOffset Now => _clock.GetUtcNow();

    // Separate from the marker file lock so callers can read and update markers during the action.
    internal async Task<IDisposable> LockActionAsync(string action, CancellationToken cancellationToken)
    {
        if (_path is null)
        {
            var gate = _actionGates.GetOrAdd(action, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ActionLease(gate);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var lockPath = $"{_path}.{action}.lock";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return OpenLock(lockPath); }
            catch (IOException) when (DateTime.UtcNow < deadline)
            { await Task.Delay(25, cancellationToken).ConfigureAwait(false); }
        }
    }

    private sealed class ActionLease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }

    private static string Key(string account, string action) => $"{account.ToLowerInvariant()}|{action}";

    /// <summary>Reads, changes and writes the marker file as one step that is serialized across processes
    /// (an exclusive lock file) and replaces the file atomically, so concurrent CLI/MCP/Desktop writers cannot
    /// overwrite each other's markers.</summary>
    private T Transact<T>(Func<Dictionary<string, string>, T> body, Func<T, bool>? shouldWrite = null)
    {
        if (_path is null) return body(_memory);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        using var gate = AcquireLock();
        var map = Load();
        var result = body(map);
        if (shouldWrite?.Invoke(result) == true)
        {
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(map));
            File.Move(temp, _path, overwrite: true);
        }
        return result;
    }

    private FileStream AcquireLock()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try { return OpenLock(_path + ".lock"); }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(25); }
        }
    }

    private static FileStream OpenLock(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private Dictionary<string, string> Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path!))
                ?? throw new JsonException("Expected a map of daily markers.");
        }
        catch (FileNotFoundException)
        {
            return new();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"The daily marker file '{_path}' could not be read. Daily marker changes were stopped.", exception);
        }
    }
}
