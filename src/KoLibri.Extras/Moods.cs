using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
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

/// <summary>Thrown when a stored <c>moods.json</c> cannot be parsed or fails schema validation.</summary>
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
/// Writes atomically via <c>.tmp</c> + <see cref="File.Move(string, string, bool)"/> and never overwrites a corrupt file.
/// </summary>
public sealed class MoodStore
{
    public const int CurrentVersion = 1;
    public const string DefaultProfileName = "default";

    private static readonly Regex SafeIdRegex = new("^[a-z0-9_-]{1,32}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private MoodStore(string filePath)
    {
        FilePath = filePath;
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

    public static MoodStore ForAccount(string stateRoot, string accountId)
    {
        if (string.IsNullOrWhiteSpace(stateRoot))
            throw new ArgumentException("A state root directory is required.", nameof(stateRoot));
        ValidateIdentifier(accountId, nameof(accountId));
        var fullRoot = Path.GetFullPath(stateRoot);
        var path = Path.GetFullPath(Path.Combine(fullRoot, "accounts", accountId, "moods.json"));
        var normalizedRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!path.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException($"Account path '{accountId}' escapes state root.", nameof(accountId));
        return new MoodStore(path);
    }

    public IReadOnlyDictionary<string, MoodProfile> Load()
    {
        if (!File.Exists(FilePath))
            return new Dictionary<string, MoodProfile>(StringComparer.Ordinal);

        string text;
        try { text = File.ReadAllText(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MoodStoreException($"Could not read mood file '{FilePath}': {ex.Message}", ex);
        }

        MoodFileDocument? doc;
        try { doc = JsonSerializer.Deserialize<MoodFileDocument>(text, JsonOptions); }
        catch (JsonException ex)
        {
            throw new MoodStoreException($"Mood file '{FilePath}' contains invalid JSON: {ex.Message}", ex);
        }

        if (doc is null || doc.Version != CurrentVersion || doc.Profiles is null)
            throw new MoodStoreException($"Mood file '{FilePath}' has an unsupported or invalid schema (expected version {CurrentVersion}).");

        var result = new Dictionary<string, MoodProfile>(StringComparer.Ordinal);
        foreach (var (profileName, profileDoc) in doc.Profiles)
        {
            if (string.IsNullOrEmpty(profileName) || !SafeIdRegex.IsMatch(profileName))
                throw new MoodStoreException($"Mood file '{FilePath}' contains an invalid profile name '{profileName}'.");
            if (profileDoc?.Entries is null)
                throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' is missing its entries array.");
            var entries = new List<MoodEntry>(profileDoc.Entries.Count);
            var seenIds = new HashSet<int>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in profileDoc.Entries)
            {
                if (raw is null || raw.EffectId <= 0 || string.IsNullOrWhiteSpace(raw.EffectName)
                    || raw.MinTurns < 1 || raw.Id <= 0 || raw.Times < 1
                    || !Enum.IsDefined(typeof(MoodStepKind), raw.Kind))
                    throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains an invalid entry.");
                var name = raw.EffectName.Trim();
                if (!seenIds.Add(raw.EffectId) || !seenNames.Add(name))
                    throw new MoodStoreException($"Mood profile '{profileName}' in '{FilePath}' contains duplicate effect '{name}' (#{raw.EffectId}).");
                entries.Add(new MoodEntry(raw.EffectId, name, raw.MinTurns, raw.Kind, raw.Id, raw.Times));
            }
            result[profileName] = new MoodProfile(profileName, entries);
        }
        return result;
    }

    public MoodProfile GetProfile(string name = DefaultProfileName)
    {
        ValidateIdentifier(name, nameof(name));
        var profiles = Load();
        return profiles.TryGetValue(name, out var profile)
            ? profile
            : new MoodProfile(name, Array.Empty<MoodEntry>());
    }

    public void Save(MoodProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateIdentifier(profile.Name, nameof(profile));
        MoodCompiler.ValidateEntries(profile.Entries);

        var existing = new Dictionary<string, MoodProfile>(Load(), StringComparer.Ordinal);
        existing[profile.Name] = new MoodProfile(profile.Name, profile.Entries.Select(e => e with { EffectName = e.EffectName.Trim() }).ToArray());
        WriteAtomic(existing);
    }

    public bool Remove(string profile, int effectId)
    {
        ValidateIdentifier(profile, nameof(profile));
        if (effectId <= 0) throw new ArgumentOutOfRangeException(nameof(effectId), "Effect ID must be positive.");
        var existing = new Dictionary<string, MoodProfile>(Load(), StringComparer.Ordinal);
        if (!existing.TryGetValue(profile, out var current)) return false;
        var filtered = current.Entries.Where(e => e.EffectId != effectId).ToArray();
        if (filtered.Length == current.Entries.Count) return false;
        existing[profile] = new MoodProfile(profile, filtered);
        WriteAtomic(existing);
        return true;
    }

    public bool Clear(string profile)
    {
        ValidateIdentifier(profile, nameof(profile));
        var existing = new Dictionary<string, MoodProfile>(Load(), StringComparer.Ordinal);
        if (!existing.TryGetValue(profile, out var current) || current.Entries.Count == 0)
            return false;
        existing[profile] = new MoodProfile(profile, Array.Empty<MoodEntry>());
        WriteAtomic(existing);
        return true;
    }

    private void WriteAtomic(Dictionary<string, MoodProfile> profiles)
    {
        var doc = new MoodFileDocument
        {
            Version = CurrentVersion,
            Profiles = profiles.ToDictionary(
                kv => kv.Key,
                kv => new MoodProfileDocument
                {
                    Entries = kv.Value.Entries.Select(e => new MoodEntryDocument
                    {
                        EffectId = e.EffectId,
                        EffectName = e.EffectName,
                        MinTurns = e.MinTurns,
                        Kind = e.Kind,
                        Id = e.Id,
                        Times = e.Times
                    }).ToList()
                },
                StringComparer.Ordinal)
        };
        var dir = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(dir);
        var tmp = FilePath + ".tmp";
        var json = JsonSerializer.Serialize(doc, JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, FilePath, overwrite: true);
    }

    private sealed class MoodFileDocument
    {
        public int Version { get; set; }
        public Dictionary<string, MoodProfileDocument>? Profiles { get; set; }
    }

    private sealed class MoodProfileDocument
    {
        public List<MoodEntryDocument>? Entries { get; set; }
    }

    private sealed class MoodEntryDocument
    {
        public int EffectId { get; set; }
        public string? EffectName { get; set; }
        public int MinTurns { get; set; }
        public MoodStepKind Kind { get; set; }
        public int Id { get; set; }
        public int Times { get; set; } = 1;
    }
}

/// <summary>Compiles a <see cref="MoodProfile"/> into an <see cref="IRecoveryPolicy"/> for <see cref="RunRequest.Recovery"/>.</summary>
public static class MoodCompiler
{
    public static int StepsPerTurn(MoodProfile profile)
        => Math.Max(5, (profile?.Entries.Count ?? 0) + 2);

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
            if (entry.Times < 1)
                throw new ArgumentException($"Mood entry '{entry.EffectName}' times must be at least 1.", nameof(entries));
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
            var step = entry.Kind == MoodStepKind.Cast
                ? RecoveryStep.Cast(new SkillRef(entry.Id), entry.Times)
                : RecoveryStep.UseItem(new ItemRef(entry.Id));
            var inner = RecoveryPolicies.Upkeep(entry.EffectId, entry.MinTurns, step);
            policies.Add(new GuardedMoodEntryPolicy(entry, inner, data));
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

    private sealed class GuardedMoodEntryPolicy(MoodEntry entry, IRecoveryPolicy inner, GameData data) : IRecoveryPolicy
    {
        public RecoveryStep Next(RecoveryContext context)
        {
            var currentTurns = CurrentTurnsFor(context.Status, entry);
            if (currentTurns >= entry.MinTurns)
                return RecoveryStep.None;

            var next = inner.Next(context);
            if (next.Kind is RecoveryStepKind.None or RecoveryStepKind.NeedInventory or RecoveryStepKind.Stop)
                return next;

            if (entry.Kind == MoodStepKind.Cast)
            {
                var skill = data.Skill(new SkillRef(entry.Id));
                var mpCost = (skill?.MpCost ?? 0) * entry.Times;
                if (mpCost > 0 && context.Status.Mp < mpCost)
                {
                    var label = skill?.Name ?? $"skill #{entry.Id}";
                    return RecoveryStep.Stop(
                        $"Not enough MP to cast {label} for {entry.EffectName} (need {mpCost}, have {context.Status.Mp}).");
                }
            }
            else if (entry.Kind == MoodStepKind.UseItem)
            {
                if (context.Inventory is null) return RecoveryStep.NeedsInventory;
                var owned = context.Inventory.Count(new ItemRef(entry.Id));
                if (owned < entry.Times)
                {
                    var label = data.Item(new ItemRef(entry.Id))?.Name ?? $"item #{entry.Id}";
                    return RecoveryStep.Stop(
                        $"Not enough {label} for {entry.EffectName} (need {entry.Times}, have {owned}).");
                }
            }

            return next;
        }
    }
}

/// <summary>Read-only preview and immediate execution of a <see cref="MoodProfile"/>.</summary>
public static class MoodExecutor
{
    public const int DefaultMaxSteps = 20;
    public const int HardMaxSteps = 50;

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
                var mpCost = ResolveSkillMpCost(entry.Id, data, catalog) * entry.Times;
                verdict = mpCost > 0 && status.Mp < mpCost ? "no-mp" : "needs-cast";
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

    /// <summary>Read-only preview: reads status (and inventory only when an item entry exists), sends 0 write POSTs.</summary>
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
        return Evaluate(profile, status, inventory, session.Client.Data);
    }

    /// <summary>
    /// Executes mood steps until every entry meets <see cref="MoodEntry.MinTurns"/> or a guard/progress limit stops it.
    /// Checks MP and inventory before every POST and verifies strict turn progress after every step.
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
                var mpCost = (skill?.MpCost ?? 0) * nextEntry.Times;
                if (mpCost > 0 && status.Mp < mpCost)
                {
                    var label = skill?.Name ?? $"skill #{nextEntry.Id}";
                    return new MoodApplyResult(false, steps.ToArray(),
                        $"Not enough MP to cast {label} for {nextEntry.EffectName} (need {mpCost}, have {status.Mp}).");
                }
            }
            else
            {
                inventory ??= await session.Inventory.GetAsync(refresh: true, ct).ConfigureAwait(false);
                var owned = inventory.Count(new ItemRef(nextEntry.Id));
                if (owned < nextEntry.Times)
                {
                    var label = data.Item(new ItemRef(nextEntry.Id))?.Name ?? $"item #{nextEntry.Id}";
                    return new MoodApplyResult(false, steps.ToArray(),
                        $"Not enough {label} for {nextEntry.EffectName} (need {nextEntry.Times}, have {owned}).");
                }
            }

            var turnsBefore = MoodCompiler.CurrentTurnsFor(status, nextEntry);
            var step = nextEntry.Kind == MoodStepKind.Cast
                ? RecoveryStep.Cast(new SkillRef(nextEntry.Id), nextEntry.Times)
                : new RecoveryStep(RecoveryStepKind.UseItem, nextEntry.Id, nextEntry.Times);

            ActionResult actionResult = nextEntry.Kind == MoodStepKind.Cast
                ? await session.Character.CastAsync(new SkillRef(nextEntry.Id), nextEntry.Times, ct).ConfigureAwait(false)
                : await session.Character.UseAsync(new ItemRef(nextEntry.Id), nextEntry.Times, ct).ConfigureAwait(false);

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

    private static int ResolveSkillMpCost(int skillId, GameData? data, KoLmafiaCatalog? catalog)
    {
        if (data?.Skill(new SkillRef(skillId)) is { } info) return info.MpCost;
        if (catalog?.Skills.FirstOrDefault(s => s.Id == skillId) is { } rec) return rec.MpCost;
        return 0;
    }
}

/// <summary>Offline parsing and catalog resolution for mood effects and steps (shared by CLI and Desktop).</summary>
public static class MoodParser
{
    public sealed record ResolvedEffect(int Id, string Name);
    public sealed record ResolvedStep(MoodStepKind Kind, int Id, int Times, string TargetName);

    public static ResolvedEffect ResolveEffect(string text, KoLmafiaCatalog? catalog)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new ArgumentException("Effect name or ID is required.");

        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            var found = catalog?.Effects.FirstOrDefault(e => e.Id == id);
            return new ResolvedEffect(id, found is not null ? Decode(found.Name) : $"Effect #{id}");
        }

        if (catalog is null)
            throw new ArgumentException($"Unknown effect '{trimmed}' (no catalog loaded; pass a numeric effect ID).");

        var matches = catalog.Effects
            .Where(e => e.Id > 0 && string.Equals(Decode(e.Name), trimmed, StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.Id)
            .Select(g => g.First())
            .ToArray();

        if (matches.Length == 0)
            throw new ArgumentException($"Unknown effect '{trimmed}'.");
        if (matches.Length > 1)
            throw new ArgumentException(
                $"Ambiguous effect name '{trimmed}' (IDs: {string.Join(", ", matches.Select(m => m.Id))}). Pass the effect ID instead.");
        return new ResolvedEffect(matches[0].Id, Decode(matches[0].Name));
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
            var name = data?.Skill(new SkillRef(entry.Id))?.Name
                ?? catalog?.Skills.FirstOrDefault(s => s.Id == entry.Id)?.Name;
            var label = !string.IsNullOrWhiteSpace(name) ? Decode(name) : entry.Id.ToString(CultureInfo.InvariantCulture);
            return entry.Times > 1 ? $"cast {entry.Times} {label}" : $"skill:{label}";
        }
        else
        {
            var idText = entry.Id.ToString(CultureInfo.InvariantCulture);
            var name = data?.Item(new ItemRef(entry.Id))?.Name
                ?? catalog?.Items.FirstOrDefault(i => i.Id == idText)?.Name;
            var label = !string.IsNullOrWhiteSpace(name) ? Decode(name) : idText;
            return entry.Times > 1 ? $"use {entry.Times} {label}" : $"item:{label}";
        }
    }

    private static (int Times, string Target) SplitCountAndTarget(string rest)
    {
        if (string.IsNullOrWhiteSpace(rest)) return (1, string.Empty);
        var space = rest.IndexOf(' ');
        if (space > 0
            && int.TryParse(rest[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            && count >= 1)
        {
            var remainder = rest[(space + 1)..].Trim().Trim('"');
            if (remainder.Length > 0)
                return (count, remainder);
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

    private static string Decode(string value)
        => value.Contains('&') ? WebUtility.HtmlDecode(value).Trim() : value.Trim();
}
