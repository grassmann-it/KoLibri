using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KoLibri.Extras;

/// <summary>Allowed mood actions: casting a skill or using an item. Resting is intentionally forbidden.</summary>
public enum MoodStepKind
{
    Cast,
    UseItem
}

/// <summary>One buff-upkeep rule in a mood profile.</summary>
public sealed record MoodEntry(
    int EffectId,
    string EffectName,
    int MinTurns,
    MoodStepKind Kind,
    int Id,
    int Times = 1);

/// <summary>Named collection of buff-upkeep rules for an account.</summary>
public sealed record MoodProfile(string Name, IReadOnlyList<MoodEntry> Entries);

/// <summary>Thrown when a stored <c>moods.json</c> cannot be parsed, locked, or fails schema validation.</summary>
public sealed class MoodStoreException : Exception
{
    public MoodStoreException(string message) : base(message) { }
    public MoodStoreException(string message, Exception? innerException) : base(message, innerException) { }
}

/// <summary>Read-only preview verdict for one mood entry.</summary>
public sealed record MoodEntryPreview(MoodEntry Entry, int CurrentTurns, string Verdict);

/// <summary>Outcome of applying a mood profile immediately.</summary>
public sealed record MoodApplyResult(bool Satisfied, IReadOnlyList<RecoveryStep> Steps, string? StopReason);

/// <summary>
/// Per-account JSON store for mood profiles at <c>&lt;stateRoot&gt;/accounts/&lt;accountId&gt;/moods.json</c>.
/// Serializes updates across threads and processes via a <c>.lock</c> file, writes atomically via a unique
/// <c>.tmp</c> file + <see cref="File.Move(string, string, bool)"/>, and never overwrites a corrupt file.
/// </summary>
public sealed class MoodStore
{
    public const int CurrentVersion = 1;
    public const string DefaultProfileName = "default";
    public const int DefaultLockTimeoutMs = 5_000;
    public const int MinLockTimeoutMs = 50;
    public const int MaxLockTimeoutMs = 60_000;

    private static readonly Regex SafeIdRegex = new(@"^[a-z0-9_-]{1,32}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, object> ProcessGates = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions WriteJsonOptions = new() { WriteIndented = true };

    private readonly TimeSpan _lockTimeout;

    private MoodStore(string filePath, int lockTimeoutMs)
    {
        FilePath = filePath;
        _lockTimeout = TimeSpan.FromMilliseconds(lockTimeoutMs);
    }

    public string FilePath { get; }

    public static string DefaultRoot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Environment.CurrentDirectory, ".kolibri")
            : Path.Combine(localAppData, "KoLibri");
    }

    public static void ValidateIdentifier(string value, string paramName)
    {
        if (string.IsNullOrEmpty(value) || !SafeIdRegex.IsMatch(value))
            throw new ArgumentException(
                $"Invalid {paramName} '{value}'. Only lowercase ASCII letters, digits, '-' and '_' (1..32 chars) are allowed.",
                paramName);
    }

    public static MoodStore ForAccount(string stateRoot, string accountId, int lockTimeoutMs = DefaultLockTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(stateRoot))
            throw new ArgumentException("A state root directory is required.", nameof(stateRoot));
        if (lockTimeoutMs is < MinLockTimeoutMs or > MaxLockTimeoutMs)
            throw new ArgumentOutOfRangeException(nameof(lockTimeoutMs),
                $"Lock timeout must be between {MinLockTimeoutMs} and {MaxLockTimeoutMs} ms.");
        ValidateIdentifier(accountId, nameof(accountId));
        var fullRoot = Path.GetFullPath(stateRoot);
        var path = Path.GetFullPath(Path.Combine(fullRoot, "accounts", accountId, "moods.json"));
        var normalizedRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!path.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException($"Account path '{accountId}' escapes state root.", nameof(accountId));
        return new MoodStore(path, lockTimeoutMs);
    }

    public IReadOnlyDictionary<string, MoodProfile> Load()
        => LoadUnlocked();

    public MoodProfile GetProfile(string name = DefaultProfileName)
    {
        ValidateIdentifier(name, nameof(name));
        var profiles = LoadUnlocked();
        return profiles.TryGetValue(name, out var profile)
            ? profile
            : new MoodProfile(name, Array.Empty<MoodEntry>());
    }

    public MoodProfile MutateProfile(string profileName, Func<MoodProfile, MoodProfile> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        return MutateProfile(profileName, current =>
        {
            var next = mutator(current) ?? throw new ArgumentException("Updated mood profile cannot be null.", nameof(mutator));
            return (next, next);
        });
    }

    public T MutateProfile<T>(string profileName, Func<MoodProfile, (MoodProfile? Updated, T Result)> mutator)
    {
        ValidateIdentifier(profileName, nameof(profileName));
        ArgumentNullException.ThrowIfNull(mutator);

        using var @lock = AcquireLock();
        var existing = new Dictionary<string, MoodProfile>(LoadUnlocked(), StringComparer.Ordinal);
        var current = existing.TryGetValue(profileName, out var found)
            ? found
            : new MoodProfile(profileName, Array.Empty<MoodEntry>());

        var (updated, result) = mutator(current);
        if (updated is not null)
        {
            ValidateIdentifier(updated.Name, nameof(updated));
            if (!string.Equals(updated.Name, profileName, StringComparison.Ordinal))
                throw new ArgumentException($"Mutated profile name '{updated.Name}' must match '{profileName}'.", nameof(mutator));
            MoodCompiler.ValidateEntries(updated.Entries);
            existing[profileName] = new MoodProfile(
                profileName,
                updated.Entries.Select(e => e with { EffectName = e.EffectName.Trim() }).ToArray());
            WriteUnlocked(existing);
        }
        return result;
    }

    public void Save(MoodProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateIdentifier(profile.Name, nameof(profile));
        MoodCompiler.ValidateEntries(profile.Entries);
        MutateProfile(profile.Name, _ => (profile, 0));
    }

    public bool Remove(string profile, int effectId)
    {
        ValidateIdentifier(profile, nameof(profile));
        if (effectId <= 0) throw new ArgumentOutOfRangeException(nameof(effectId), "Effect ID must be positive.");
        return MutateProfile(profile, current =>
        {
            var filtered = current.Entries.Where(e => e.EffectId != effectId).ToArray();
            return filtered.Length == current.Entries.Count
                ? (null, false)
                : (new MoodProfile(profile, filtered), true);
        });
    }

    public bool Clear(string profile)
    {
        ValidateIdentifier(profile, nameof(profile));
        return MutateProfile(profile, current =>
            current.Entries.Count == 0
                ? (null, false)
                : (new MoodProfile(profile, Array.Empty<MoodEntry>()), true));
    }

    private Dictionary<string, MoodProfile> LoadUnlocked()
    {
        if (!File.Exists(FilePath))
            return new Dictionary<string, MoodProfile>(StringComparer.Ordinal);

        string text;
        try { text = File.ReadAllText(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MoodStoreException($"Could not read mood file '{FilePath}': {ex.Message}", ex);
        }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException ex)
        {
            throw new MoodStoreException($"Mood file '{FilePath}' contains invalid JSON: {ex.Message}", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetProperty(root, "version", out var versionEl)
                || versionEl.ValueKind != JsonValueKind.Number
                || !versionEl.TryGetInt32(out var version)
                || version != CurrentVersion
                || !TryGetProperty(root, "profiles", out var profilesEl)
                || profilesEl.ValueKind != JsonValueKind.Object)
            {
                throw new MoodStoreException($"Mood file '{FilePath}' has an unsupported or invalid schema (expected version {CurrentVersion}).");
            }

            var result = new Dictionary<string, MoodProfile>(StringComparer.Ordinal);
            foreach (var profileProp in profilesEl.EnumerateObject())
            {
                var profileName = profileProp.Name;
                if (string.IsNullOrEmpty(profileName) || !SafeIdRegex.IsMatch(profileName))
                    throw new MoodStoreException($"Mood file '{FilePath}' contains an invalid profile name '{profileName}'.");
                if (!result.TryAdd(profileName, null!))
                    throw new MoodStoreException($"Mood file '{FilePath}' contains duplicate profile '{profileName}'.");

                var profileObj = profileProp.Value;
                if (profileObj.ValueKind != JsonValueKind.Object
                    || !TryGetProperty(profileObj, "entries", out var entriesEl)
                    || entriesEl.ValueKind != JsonValueKind.Array)
                {
                    throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' is missing its entries array.");
                }

                var entries = new List<MoodEntry>();
                var seenIds = new HashSet<int>();
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in entriesEl.EnumerateArray())
                {
                    if (raw.ValueKind != JsonValueKind.Object)
                        throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains a non-object entry.");

                    if (!TryGetProperty(raw, "effectId", out var effectIdEl)
                        || effectIdEl.ValueKind != JsonValueKind.Number
                        || !effectIdEl.TryGetInt32(out var effectId)
                        || effectId <= 0)
                        throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains an invalid effectId.");

                    if (!TryGetProperty(raw, "effectName", out var effectNameEl)
                        || effectNameEl.ValueKind != JsonValueKind.String
                        || string.IsNullOrWhiteSpace(effectNameEl.GetString()))
                        throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains an invalid effectName.");

                    if (!TryGetProperty(raw, "minTurns", out var minTurnsEl)
                        || minTurnsEl.ValueKind != JsonValueKind.Number
                        || !minTurnsEl.TryGetInt32(out var minTurns)
                        || minTurns <= 0)
                        throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains an invalid minTurns.");

                    if (!TryGetProperty(raw, "kind", out var kindEl)
                        || kindEl.ValueKind != JsonValueKind.String)
                        throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' is missing a valid 'kind' string ('Cast' or 'UseItem').");

                    var kindStr = kindEl.GetString();
                    MoodStepKind kind = kindStr switch
                    {
                        not null when kindStr.Equals("Cast", StringComparison.OrdinalIgnoreCase) => MoodStepKind.Cast,
                        not null when kindStr.Equals("UseItem", StringComparison.OrdinalIgnoreCase) => MoodStepKind.UseItem,
                        _ => throw new MoodStoreException(
                            $"Mood profile '{profileName}' in '{FilePath}' has invalid step kind '{kindStr}' (expected 'Cast' or 'UseItem').")
                    };

                    if (!TryGetProperty(raw, "id", out var idEl)
                        || idEl.ValueKind != JsonValueKind.Number
                        || !idEl.TryGetInt32(out var id)
                        || id <= 0)
                        throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains an invalid skill/item id.");

                    var times = 1;
                    if (TryGetProperty(raw, "times", out var timesEl))
                    {
                        if (timesEl.ValueKind != JsonValueKind.Number
                            || !timesEl.TryGetInt32(out times)
                            || times < 1
                            || times > MoodCompiler.MaxTimes)
                        {
                            throw new MoodStoreException(
                                $"Mood profile '{profileName}' in '{FilePath}' contains an invalid times value (expected 1..{MoodCompiler.MaxTimes}).");
                        }
                    }

                    var name = effectNameEl.GetString()!.Trim();
                    if (!seenIds.Add(effectId) || !seenNames.Add(name))
                        throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains duplicate effect '{name}' (#{effectId}).");

                    entries.Add(new MoodEntry(effectId, name, minTurns, kind, id, times));
                }

                result[profileName] = new MoodProfile(profileName, entries);
            }
            return result;
        }
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private void WriteUnlocked(Dictionary<string, MoodProfile> profiles)
    {
        var profilesObj = new JsonObject();
        foreach (var (profileName, profile) in profiles)
        {
            var arr = new JsonArray();
            foreach (var e in profile.Entries)
            {
                arr.Add(new JsonObject
                {
                    ["effectId"] = e.EffectId,
                    ["effectName"] = e.EffectName,
                    ["minTurns"] = e.MinTurns,
                    ["kind"] = e.Kind == MoodStepKind.Cast ? "Cast" : "UseItem",
                    ["id"] = e.Id,
                    ["times"] = e.Times
                });
            }
            profilesObj[profileName] = new JsonObject { ["entries"] = arr };
        }
        var root = new JsonObject
        {
            ["version"] = CurrentVersion,
            ["profiles"] = profilesObj
        };

        var dir = Path.GetDirectoryName(FilePath)!;
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MoodStoreException($"Could not create mood directory '{dir}': {ex.Message}", ex);
        }

        var tmp = $"{FilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = root.ToJsonString(WriteJsonOptions);
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MoodStoreException($"Could not write mood file '{FilePath}': {ex.Message}", ex);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private LockHandle AcquireLock()
    {
        var lockPath = FilePath + ".lock";
        var dir = Path.GetDirectoryName(FilePath)!;
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MoodStoreException($"Could not create mood directory '{dir}': {ex.Message}", ex);
        }

        var gate = ProcessGates.GetOrAdd(lockPath, static _ => new object());
        var start = Environment.TickCount64;
        if (!Monitor.TryEnter(gate, _lockTimeout))
            throw new MoodStoreException($"Timed out waiting for mood store lock '{lockPath}'.");

        try
        {
            while (true)
            {
                try
                {
                    var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    return new LockHandle(gate, stream);
                }
                catch (IOException ex) when (Environment.TickCount64 - start < (long)_lockTimeout.TotalMilliseconds)
                {
                    _ = ex;
                    Thread.Sleep(25);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new MoodStoreException($"Could not acquire mood store lock '{lockPath}': {ex.Message}", ex);
                }
            }
        }
        catch
        {
            Monitor.Exit(gate);
            throw;
        }
    }

    private sealed class LockHandle(object gate, FileStream stream) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { stream.Dispose(); }
            finally { Monitor.Exit(gate); }
        }
    }
}

/// <summary>Compiles a <see cref="MoodProfile"/> into an <see cref="IRecoveryPolicy"/> for <see cref="RunRequest.Recovery"/>.</summary>
public static class MoodCompiler
{
    public const int MaxTimes = 50;

    public static int StepsPerTurn(MoodProfile profile)
        => Math.Max(5, (profile?.Entries.Sum(e => e.Kind == MoodStepKind.UseItem ? e.Times : 1) ?? 0) + 2);

    public static void ValidateEntries(IReadOnlyList<MoodEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var seenIds = new HashSet<int>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (entry.EffectId <= 0)
                throw new ArgumentException($"Mood entry effect ID must be positive (got {entry.EffectId}).", nameof(entries));
            if (string.IsNullOrWhiteSpace(entry.EffectName))
                throw new ArgumentException($"Mood entry for effect #{entry.EffectId} must have a non-empty effect name.", nameof(entries));
            if (entry.MinTurns < 1)
                throw new ArgumentException($"Mood entry '{entry.EffectName}' minTurns must be at least 1.", nameof(entries));
            if (entry.Id <= 0)
                throw new ArgumentException($"Mood entry '{entry.EffectName}' skill/item ID must be positive.", nameof(entries));
            if (entry.Times is < 1 or > MaxTimes)
                throw new ArgumentException($"Mood entry '{entry.EffectName}' times must be between 1 and {MaxTimes} (got {entry.Times}).", nameof(entries));
            if (!Enum.IsDefined(typeof(MoodStepKind), entry.Kind))
                throw new ArgumentException($"Mood entry '{entry.EffectName}' has an unsupported step kind '{entry.Kind}'.", nameof(entries));
            var trimmedName = entry.EffectName.Trim();
            if (!seenIds.Add(entry.EffectId))
                throw new ArgumentException($"Duplicate mood entry for effect #{entry.EffectId} ('{trimmedName}').", nameof(entries));
            if (!seenNames.Add(trimmedName))
                throw new ArgumentException($"Duplicate mood entry for effect '{trimmedName}'.", nameof(entries));
        }
    }

    public static IRecoveryPolicy ToRecoveryPolicy(MoodProfile profile, GameData data)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(data);
        ValidateEntries(profile.Entries);
        if (profile.Entries.Count == 0)
            return RecoveryPolicies.None;

        var policies = new List<IRecoveryPolicy>(profile.Entries.Count);
        foreach (var entry in profile.Entries)
        {
            policies.Add(new GuardedMoodEntryPolicy(entry, data));
        }
        return policies.Count == 1 ? policies[0] : RecoveryPolicies.Combine(policies.ToArray());
    }

    internal static int CurrentTurnsFor(Status status, MoodEntry entry)
    {
        var max = 0;
        var targetName = entry.EffectName.Trim();
        foreach (var active in status.Effects)
        {
            var idMatch = active.Id > 0 && active.Id == entry.EffectId;
            var nameMatch = active.Id == 0
                && targetName.Length > 0
                && string.Equals(active.Name.Trim(), targetName, StringComparison.OrdinalIgnoreCase);
            if ((idMatch || nameMatch) && active.Turns > max)
                max = active.Turns;
        }
        return max;
    }

    private sealed class GuardedMoodEntryPolicy(MoodEntry entry, GameData data) : IRecoveryPolicy
    {
        public RecoveryStep Next(RecoveryContext context)
        {
            var currentTurns = CurrentTurnsFor(context.Status, entry);
            if (currentTurns >= entry.MinTurns)
                return RecoveryStep.None;

            if (entry.Kind == MoodStepKind.Cast)
            {
                var castStep = RecoveryStep.Cast(new SkillRef(entry.Id), entry.Times);
                if (context.DoneThisTurn.Contains(castStep))
                    return RecoveryStep.None;

                var skill = data.Skill(new SkillRef(entry.Id));
                if (skill is null)
                    return RecoveryStep.Stop($"Unknown skill #{entry.Id}; MP cost cannot be verified.");

                var mpCost = (long)skill.MpCost * entry.Times;
                if (mpCost > 0 && context.Status.Mp < mpCost)
                {
                    return RecoveryStep.Stop(
                        $"Not enough MP to cast {skill.Name} for {entry.EffectName} (need {mpCost}, have {context.Status.Mp}).");
                }

                return castStep;
            }
            else
            {
                var itemStep = RecoveryStep.UseItem(new ItemRef(entry.Id));
                var done = context.DoneThisTurn.Count(s => s == itemStep);
                if (done >= entry.Times)
                    return RecoveryStep.None;

                if (context.Inventory is null)
                    return RecoveryStep.NeedsInventory;

                var owned = context.Inventory.Count(new ItemRef(entry.Id));
                var needed = entry.Times - done;
                if (owned < needed)
                {
                    var label = data.Item(new ItemRef(entry.Id))?.Name ?? $"item #{entry.Id}";
                    return RecoveryStep.Stop(
                        $"Not enough {label} for {entry.EffectName} (need {needed}, have {owned}).");
                }

                return itemStep;
            }
        }
    }
}

/// <summary>Read-only preview and immediate execution of a <see cref="MoodProfile"/>.</summary>
public static class MoodExecutor
{
    public const int DefaultMaxSteps = 20;
    public const int HardMaxSteps = 50;

    /// <summary>
    /// Pure offline preview against an already-fetched <see cref="Status"/>, optional <see cref="Inventory"/>,
    /// and <see cref="GameData"/> (zero network activity, zero POSTs).
    /// </summary>
    public static IReadOnlyList<MoodEntryPreview> Preview(
        Status status, Inventory? inventory, MoodProfile profile, GameData data)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(data);
        return Evaluate(profile, status, inventory, data, catalog: null);
    }

    /// <summary>Offline evaluation against an already-known <see cref="Status"/> and optional <see cref="Inventory"/>.</summary>
    public static IReadOnlyList<MoodEntryPreview> Evaluate(
        MoodProfile profile, Status status, Inventory? inventory, GameData? data = null, KoLmafiaCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(status);
        MoodCompiler.ValidateEntries(profile.Entries);

        var result = new List<MoodEntryPreview>(profile.Entries.Count);
        foreach (var entry in profile.Entries)
        {
            var turns = MoodCompiler.CurrentTurnsFor(status, entry);
            string verdict;
            if (turns >= entry.MinTurns)
            {
                verdict = "ok";
            }
            else if (entry.Kind == MoodStepKind.Cast)
            {
                if (!TryResolveSkillMpCost(entry.Id, data, catalog, out var unitMpCost))
                {
                    verdict = "unknown-skill";
                }
                else
                {
                    var mpCost = (long)unitMpCost * entry.Times;
                    verdict = mpCost > 0 && status.Mp < mpCost ? "no-mp" : "needs-cast";
                }
            }
            else
            {
                verdict = inventory is not null && inventory.Count(new ItemRef(entry.Id)) < entry.Times
                    ? "no-item"
                    : "needs-item";
            }
            result.Add(new MoodEntryPreview(entry, turns, verdict));
        }
        return result;
    }

    /// <summary>
    /// Read-only preview: reads status (and inventory only when an item entry exists), sends 0 write POSTs.
    /// Callers must pass a read-only, no-reconnect session (e.g. opened without automatic password re-login,
    /// such as CLI <c>OpenReadOnlyNoReconnectAsync</c>) so an expired cookie never triggers a <c>login.php</c> POST;
    /// for strictly offline evaluation with zero network calls, use <see cref="Preview"/> instead.
    /// </summary>
    public static async Task<IReadOnlyList<MoodEntryPreview>> PreviewAsync(
        KolibriSession session, MoodProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(profile);
        MoodCompiler.ValidateEntries(profile.Entries);

        var status = await session.Character.GetStatusAsync(refresh: true, ct).ConfigureAwait(false);
        Inventory? inventory = null;
        if (profile.Entries.Any(e => e.Kind == MoodStepKind.UseItem))
            inventory = await session.Inventory.GetAsync(refresh: true, ct).ConfigureAwait(false);
        return Preview(status, inventory, profile, session.Client.Data);
    }

    /// <summary>
    /// Executes mood steps one single POST at a time (<c>CastAsync(id, 1)</c> / <c>UseAsync(id, 1)</c>) until every
    /// entry meets <see cref="MoodEntry.MinTurns"/> or a guard/progress/<paramref name="maxSteps"/> limit stops it.
    /// Counts every single POST against <paramref name="maxSteps"/>, checks MP and inventory before every single POST,
    /// and verifies strict turn progress in fresh status after every single POST.
    /// </summary>
    public static async Task<MoodApplyResult> ApplyNowAsync(
        KolibriSession session, MoodProfile profile, int maxSteps = DefaultMaxSteps, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(profile);
        MoodCompiler.ValidateEntries(profile.Entries);

        var limit = Math.Clamp(maxSteps, 1, HardMaxSteps);
        if (profile.Entries.Count == 0)
            return new MoodApplyResult(true, Array.Empty<RecoveryStep>(), null);

        var data = session.Client.Data;
        var steps = new List<RecoveryStep>();
        var status = await session.Character.GetStatusAsync(refresh: true, ct).ConfigureAwait(false);
        Inventory? inventory = null;

        while (steps.Count < limit)
        {
            var nextEntry = profile.Entries.FirstOrDefault(e => MoodCompiler.CurrentTurnsFor(status, e) < e.MinTurns);
            if (nextEntry is null)
                return new MoodApplyResult(true, steps.ToArray(), null);

            if (nextEntry.Kind == MoodStepKind.Cast)
            {
                var skill = data.Skill(new SkillRef(nextEntry.Id));
                if (skill is null)
                {
                    return new MoodApplyResult(false, steps.ToArray(),
                        $"Unknown skill #{nextEntry.Id}; MP cost cannot be verified.");
                }
                var mpCost = (long)skill.MpCost * 1L;
                if (mpCost > 0 && status.Mp < mpCost)
                {
                    return new MoodApplyResult(false, steps.ToArray(),
                        $"Not enough MP to cast {skill.Name} for {nextEntry.EffectName} (need {mpCost}, have {status.Mp}).");
                }
            }
            else
            {
                inventory ??= await session.Inventory.GetAsync(refresh: true, ct).ConfigureAwait(false);
                var owned = inventory.Count(new ItemRef(nextEntry.Id));
                if (owned < 1)
                {
                    var label = data.Item(new ItemRef(nextEntry.Id))?.Name ?? $"item #{nextEntry.Id}";
                    return new MoodApplyResult(false, steps.ToArray(),
                        $"Not enough {label} for {nextEntry.EffectName} (need 1, have {owned}).");
                }
            }

            var turnsBefore = MoodCompiler.CurrentTurnsFor(status, nextEntry);
            var step = nextEntry.Kind == MoodStepKind.Cast
                ? RecoveryStep.Cast(new SkillRef(nextEntry.Id), 1)
                : RecoveryStep.UseItem(new ItemRef(nextEntry.Id));

            ActionResult actionResult = nextEntry.Kind == MoodStepKind.Cast
                ? await session.Character.CastAsync(new SkillRef(nextEntry.Id), 1, ct).ConfigureAwait(false)
                : await session.Character.UseAsync(new ItemRef(nextEntry.Id), 1, ct).ConfigureAwait(false);

            steps.Add(step);
            if (nextEntry.Kind == MoodStepKind.UseItem)
                inventory = null;

            status = await session.Character.GetStatusAsync(refresh: true, ct).ConfigureAwait(false);

            if (actionResult.Status is ActionStatus.Rejected or ActionStatus.Unclear || actionResult.Completed < 1)
            {
                var detail = actionResult.Rejection ?? actionResult.Status.ToString();
                return new MoodApplyResult(false, steps.ToArray(),
                    $"Mood step for {nextEntry.EffectName} failed: {detail}");
            }

            var turnsAfter = MoodCompiler.CurrentTurnsFor(status, nextEntry);
            if (turnsAfter <= turnsBefore)
            {
                return new MoodApplyResult(false, steps.ToArray(),
                    $"Mood step for {nextEntry.EffectName} did not increase effect turns ({turnsBefore} -> {turnsAfter}); stopping.");
            }
        }

        var satisfied = profile.Entries.All(e => MoodCompiler.CurrentTurnsFor(status, e) >= e.MinTurns);
        return satisfied
            ? new MoodApplyResult(true, steps.ToArray(), null)
            : new MoodApplyResult(false, steps.ToArray(), $"Reached max mood steps ({limit}) before all effects met their target turns.");
    }

    private static bool TryResolveSkillMpCost(int skillId, GameData? data, KoLmafiaCatalog? catalog, out int mpCost)
    {
        if (data?.Skill(new SkillRef(skillId)) is { } info)
        {
            mpCost = info.MpCost;
            return true;
        }
        if (catalog?.Skills.FirstOrDefault(s => s.Id == skillId) is { } rec)
        {
            mpCost = rec.MpCost;
            return true;
        }
        mpCost = 0;
        return false;
    }
}

/// <summary>Offline parsing and catalog resolution for mood effects and steps (shared by CLI and Desktop).</summary>
public static class MoodParser
{
    private static readonly Regex DisambiguatedEffectRegex = new(
        @"^(?<name>.+?)\s*\(#(?<id>-?\d+)\)\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public sealed record ResolvedEffect(int Id, string Name);
    public sealed record ResolvedStep(MoodStepKind Kind, int Id, int Times, string TargetName);

    public static ResolvedEffect ResolveEffect(string text, KoLmafiaCatalog? catalog)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new ArgumentException("Effect name or ID is required.");

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            if (id <= 0)
                throw new ArgumentException($"Effect ID must be a positive integer (got '{trimmed}').");
            var found = catalog?.Effects.FirstOrDefault(e => e.Id == id);
            return new ResolvedEffect(id, found is not null ? Decode(found.Name) : $"Effect #{id}");
        }

        if (catalog is not null)
        {
            var matches = catalog.Effects
                .Where(e => e.Id > 0 && string.Equals(Decode(e.Name), trimmed, StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.Id)
                .Select(g => g.First())
                .ToArray();

            if (matches.Length == 1)
                return new ResolvedEffect(matches[0].Id, Decode(matches[0].Name));
            if (matches.Length > 1)
                throw new ArgumentException(
                    $"Ambiguous effect name '{trimmed}' (IDs: {string.Join(", ", matches.Select(m => m.Id))}). Pass the effect ID instead.");
        }

        var suffixMatch = DisambiguatedEffectRegex.Match(trimmed);
        if (suffixMatch.Success)
        {
            if (!int.TryParse(suffixMatch.Groups["id"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var suffixId)
                || suffixId <= 0)
            {
                throw new ArgumentException($"Effect ID in '{trimmed}' must be a positive integer.");
            }
            var namePart = suffixMatch.Groups["name"].Value.Trim();
            if (namePart.Length == 0)
                throw new ArgumentException($"Effect name in '{trimmed}' cannot be empty.");

            if (catalog is not null && catalog.Effects.Count > 0)
            {
                var byId = catalog.Effects.FirstOrDefault(e => e.Id == suffixId);
                if (byId is null)
                    throw new ArgumentException($"Unknown effect ID #{suffixId}.");
                var catalogName = Decode(byId.Name);
                if (!string.Equals(catalogName, namePart, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException(
                        $"Effect name '{namePart}' does not match effect #{suffixId} ('{catalogName}').");
                }
                return new ResolvedEffect(suffixId, catalogName);
            }
            return new ResolvedEffect(suffixId, namePart);
        }

        if (catalog is null)
            throw new ArgumentException($"Unknown effect '{trimmed}' (no catalog loaded; pass a numeric effect ID).");

        throw new ArgumentException($"Unknown effect '{trimmed}'.");
    }

    public static string FormatEffect(MoodEntry entry, KoLmafiaCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var trimmedName = entry.EffectName.Trim();
        if (catalog is not null)
        {
            var matches = catalog.Effects
                .Where(e => e.Id > 0 && string.Equals(Decode(e.Name), trimmedName, StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.Id)
                .Select(g => g.First())
                .ToArray();
            if (matches.Length == 1 && matches[0].Id == entry.EffectId)
                return Decode(matches[0].Name);
        }
        return $"{trimmedName} (#{entry.EffectId.ToString(CultureInfo.InvariantCulture)})";
    }

    public static ResolvedStep ParseStep(string text, KoLmafiaCatalog? catalog, GameData? data = null)
    {
        var raw = text?.Trim() ?? string.Empty;
        if (raw.Length == 0)
            throw new ArgumentException("A mood step is required (skill:ID|NAME, cast [N] ID|NAME, item:ID|NAME, or use [N] ID|NAME).");

        if (raw.Equals("rest", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("rest ", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("rest:", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Resting is not allowed in moods because it may spend adventures. Use skill:/cast or item:/use.");

        MoodStepKind kind;
        int times = 1;
        string target;

        if (raw.StartsWith("skill:", StringComparison.OrdinalIgnoreCase))
        {
            kind = MoodStepKind.Cast;
            target = raw[6..].Trim().Trim('"');
        }
        else if (raw.StartsWith("item:", StringComparison.OrdinalIgnoreCase))
        {
            kind = MoodStepKind.UseItem;
            target = raw[5..].Trim().Trim('"');
        }
        else if (raw.StartsWith("cast ", StringComparison.OrdinalIgnoreCase))
        {
            kind = MoodStepKind.Cast;
            (times, target) = SplitCountAndTarget(raw[5..].Trim());
        }
        else if (raw.StartsWith("use ", StringComparison.OrdinalIgnoreCase))
        {
            kind = MoodStepKind.UseItem;
            (times, target) = SplitCountAndTarget(raw[4..].Trim());
        }
        else
        {
            throw new ArgumentException(
                $"Invalid mood step '{raw}'. Use skill:ID|NAME, cast [N] ID|NAME, item:ID|NAME, or use [N] ID|NAME (rest is not allowed).");
        }

        if (string.IsNullOrWhiteSpace(target))
            throw new ArgumentException($"Mood step '{raw}' is missing a skill or item name/ID.");

        return kind == MoodStepKind.Cast
            ? ResolveSkill(target, times, catalog, data)
            : ResolveItem(target, times, catalog, data);
    }

    public static string FormatStep(MoodEntry entry, KoLmafiaCatalog? catalog = null, GameData? data = null)
    {
        if (entry.Kind == MoodStepKind.Cast)
        {
            var idText = entry.Id.ToString(CultureInfo.InvariantCulture);
            var name = data?.Skill(new SkillRef(entry.Id))?.Name
                ?? catalog?.Skills.FirstOrDefault(s => s.Id == entry.Id)?.Name;
            var decoded = !string.IsNullOrWhiteSpace(name) ? Decode(name) : null;
            var ambiguous = decoded is not null && catalog is not null
                && catalog.Skills.Where(s => s.Id > 0 && string.Equals(Decode(s.Name), decoded, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Id).Distinct().Count() > 1;
            var label = decoded is not null && !ambiguous ? decoded : idText;
            return entry.Times > 1 ? $"cast {entry.Times} {label}" : $"skill:{label}";
        }
        else
        {
            var idText = entry.Id.ToString(CultureInfo.InvariantCulture);
            var name = data?.Item(new ItemRef(entry.Id))?.Name
                ?? catalog?.Items.FirstOrDefault(i => i.Id == idText)?.Name;
            var decoded = !string.IsNullOrWhiteSpace(name) ? Decode(name) : null;
            var ambiguous = decoded is not null && catalog is not null
                && catalog.Items.Select(i => (Item: i, Pid: int.TryParse(i.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0))
                    .Where(x => x.Pid > 0 && string.Equals(Decode(x.Item.Name), decoded, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Pid).Distinct().Count() > 1;
            var label = decoded is not null && !ambiguous ? decoded : idText;
            return entry.Times > 1 ? $"use {entry.Times} {label}" : $"item:{label}";
        }
    }

    private static (int Times, string Target) SplitCountAndTarget(string rest)
    {
        if (string.IsNullOrWhiteSpace(rest)) return (1, string.Empty);
        var space = rest.IndexOf(' ');
        if (space > 0 && rest[0] != '"')
        {
            var prefix = rest[..space];
            var remainder = rest[(space + 1)..].Trim().Trim('"');
            var isSignedDigits = (prefix[0] is '+' or '-' && prefix.Length > 1 && prefix[1..].All(char.IsAsciiDigit))
                || prefix.All(char.IsAsciiDigit);
            if (isSignedDigits && remainder.Length > 0)
            {
                if (!int.TryParse(prefix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
                    || count < 1
                    || count > MoodCompiler.MaxTimes)
                {
                    throw new ArgumentException(
                        $"Mood step count must be between 1 and {MoodCompiler.MaxTimes} (got '{prefix}').");
                }
                return (count, remainder);
            }
        }
        return (1, rest.Trim('"'));
    }

    private static ResolvedStep ResolveSkill(string target, int times, KoLmafiaCatalog? catalog, GameData? data)
    {
        if (int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            var name = data?.Skill(new SkillRef(id))?.Name
                ?? catalog?.Skills.FirstOrDefault(s => s.Id == id)?.Name
                ?? $"Skill #{id}";
            return new ResolvedStep(MoodStepKind.Cast, id, times, Decode(name));
        }
        if (catalog is not null)
        {
            var matches = catalog.Skills
                .Where(s => s.Id > 0 && string.Equals(Decode(s.Name), target, StringComparison.OrdinalIgnoreCase))
                .GroupBy(s => s.Id)
                .Select(g => g.First())
                .ToArray();
            if (matches.Length > 1)
                throw new ArgumentException(
                    $"Ambiguous skill name '{target}' (IDs: {string.Join(", ", matches.Select(m => m.Id))}). Pass the skill ID instead.");
            if (matches.Length == 1)
                return new ResolvedStep(MoodStepKind.Cast, matches[0].Id, times, Decode(matches[0].Name));
        }
        if (data?.FindSkill(target) is { } info)
            return new ResolvedStep(MoodStepKind.Cast, info.Skill.Id, times, info.Name);
        throw new ArgumentException($"Unknown skill '{target}'.");
    }

    private static ResolvedStep ResolveItem(string target, int times, KoLmafiaCatalog? catalog, GameData? data)
    {
        if (int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            var idText = id.ToString(CultureInfo.InvariantCulture);
            var name = data?.Item(new ItemRef(id))?.Name
                ?? catalog?.Items.FirstOrDefault(i => i.Id == idText)?.Name
                ?? $"Item #{id}";
            return new ResolvedStep(MoodStepKind.UseItem, id, times, Decode(name));
        }
        if (catalog is not null)
        {
            var matches = catalog.Items
                .Select(i => (Item: i, ParsedId: int.TryParse(i.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0))
                .Where(x => x.ParsedId > 0 && string.Equals(Decode(x.Item.Name), target, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.ParsedId)
                .Select(g => g.First())
                .ToArray();
            if (matches.Length > 1)
                throw new ArgumentException(
                    $"Ambiguous item name '{target}' (IDs: {string.Join(", ", matches.Select(m => m.ParsedId))}). Pass the item ID instead.");
            if (matches.Length == 1)
                return new ResolvedStep(MoodStepKind.UseItem, matches[0].ParsedId, times, Decode(matches[0].Item.Name));
        }
        if (data is not null)
        {
            var all = data.FindAllItems(target);
            if (all.Count > 1)
                throw new ArgumentException(
                    $"Ambiguous item name '{target}' (IDs: {string.Join(", ", all.Select(m => m.Item.Id))}). Pass the item ID instead.");
            if (all.Count == 1)
                return new ResolvedStep(MoodStepKind.UseItem, all[0].Item.Id, times, all[0].Name);
        }
        throw new ArgumentException($"Unknown item '{target}'.");
    }

    public static string DecodeCatalogText(string value) => Decode(value);

    private static string Decode(string value)
        => value.Contains('&') ? WebUtility.HtmlDecode(value).Trim() : value.Trim();
}
