using System.Text.Json;
using System.Text.Json.Nodes;

namespace KoLibri.Desktop;

/// <summary>One persisted number with its default and allowed range (min/max are the UI/clamp bounds).</summary>
public sealed record SettingDefinition(string Key, string Label, double Default, double Min, double Max, string Unit);

/// <summary>One user-selected item the Daily tab consumes.</summary>
public sealed record DailyConsumable(int ItemId, string Name, int Quantity)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => $"{Name} (#{ItemId}) × {Quantity}";
}

/// <summary>Where an effective interval comes from.</summary>
public sealed record EffectiveSetting(double Value, bool OverriddenByEnvironment, string? EnvironmentVariable);

/// <summary>Combat catalog IDs and the settings for farming between turns.</summary>
public sealed record DesktopCombatSettings
{
    public string? TargetId { get; init; }
    public string? TargetName { get; init; }
    public string[] SkillIds { get; init; } = [];
    public string[] ItemIds { get; init; } = [];
    public int HealBelowHpPercent { get; init; }
    public string HealStepsText { get; init; } = "rest";
    public string UpkeepEffectText { get; init; } = "";
    public int UpkeepMinTurns { get; init; } = 5;
    public string UpkeepStepText { get; init; } = "";
    public bool StopOnMonster { get; init; }
    public string StopMonsterName { get; init; } = "";
    public bool StopOnTurtle { get; init; }
    public bool UseChoiceDefaults { get; init; } = true;
    public string ChoiceOverridesText { get; init; } = "";
    public bool MaintainMood { get; init; }
    public string MoodProfile { get; init; } = "default";
}

/// <summary>
/// Persistent desktop settings: a small, versioned, non-secret JSON file (never credentials). Every numeric
/// value has a default, a minimum and a maximum; missing, invalid or out-of-range values fall back or are clamped.
/// </summary>
public sealed class DesktopSettings
{
    public const int CurrentVersion = 1;

    public static readonly IReadOnlyList<SettingDefinition> Definitions =
    [
        new("meatPerDay", "Meat per day", 500_000, 0, 100_000_000, "Meat"),
        new("meatPerPurchase", "Meat per purchase", 250_000, 0, 100_000_000, "Meat"),
        new("unitsPerPurchase", "Units per purchase", 10, 1, 1_000, "units"),
        new("cloverThreshold", "11-leaf clover highlight price", 27_000, 1_000, 1_000_000, "Meat"),
        new("resultLimit", "Result / page limit", 50, 1, 500, "rows"),
        new("kolIntervalSeconds", "KoL request interval", 2, 1, 60, "s"),
        new("kolReadIntervalSeconds", "KoL read interval (sidebar, status, searches)", 1, 0.2, 60, "s"),
        new("kolReadConcurrency", "KoL reads in flight at once", 2, 1, 4, "requests"),
        new("kolMaxPerSecond", "KoL requests per second, all lanes", 2, 1, 5, "req/s"),
        new("pricegunIntervalSeconds", "Pricegun request interval", 2, 1, 60, "s"),
        new("cacheMinutes", "Cache duration", 20, 1, 1_440, "min"),
        new("maxStaleHours", "Maximum age of stale data", 12, 1, 168, "h"),
        new("turnBudget", "Turn budget", 100, 1, 1_000, "turns"),
        new("hpStopPercent", "HP stop", 30, 0, 100, "%"),
        new("maxCombatRounds", "Max combat rounds", 30, 1, 50, "rounds"),
        new("dailyKnucklebonesTarget", "Daily knucklebones target", 100, 0, 10_000, "knucklebones"),
        new("dailyRests", "Rests per daily run", 5, 0, 100, "rests"),
    ];

    /// <summary>Most entries one daily consumable list (booze, spleen) may hold.</summary>
    public const int MaxConsumableEntries = 20;
    /// <summary>Largest quantity per consumable entry.</summary>
    public const int MaxConsumableQuantity = 99;

    public int Version { get; set; } = CurrentVersion;
    public string? DefaultAccount { get; set; }
    /// <summary>Default ON: stale or missing sessions are renewed from the stored password at start and when KoL asks for a login.</summary>
    public bool ReloginAutomatically { get; set; } = true;
    /// <summary>Legacy flags kept so old files round-trip. Nothing reads them and the settings page no longer shows them.</summary>
    public bool PricegunDisplay { get; set; } = true;
    /// <inheritdoc cref="PricegunDisplay"/>
    public bool DailyDefaults { get; set; } = true;
    /// <inheritdoc cref="PricegunDisplay"/>
    public bool OptionalTools { get; set; } = true;
    /// <summary>Default OFF: shows the extras outside the 0.5.0 scope. See <see cref="ExperimentalFeatures"/>.</summary>
    public bool ExperimentalTools { get; set; }
    public string Theme { get; set; } = "Light";
    /// <summary>"conservative" (default) or "browser-like": base values of the read lane and the global cap; explicit numbers and environment variables still win.</summary>
    public string LimiterPreset { get; set; } = "conservative";
    public Dictionary<string, double> Numbers { get; set; } = new();
    public DesktopCombatSettings Combat { get; set; } = new();

    /// <summary>Booze the Daily tab drinks, chosen by the user (no built-in items).</summary>
    public List<DailyConsumable> BoozeItems { get; set; } = new();
    /// <summary>Spleen items the Daily tab takes, chosen by the user.</summary>
    public List<DailyConsumable> SpleenItems { get; set; } = new();
    /// <summary>Steps skipped for a day, key "Role|step" to ISO date.</summary>
    public Dictionary<string, string> SkippedSteps { get; set; } = new();
    /// <summary>Cargo Cultist Shorts pockets for the daily run, by preference ("621,484"). Empty: no pocket is picked.</summary>
    public string DailyCargoPockets { get; set; } = "";
    /// <summary>How the daily run picks the Cargo pocket: "auto" (by value, default), "list" (<see cref="DailyCargoPockets"/>) or "off".</summary>
    public string DailyCargoMode { get; set; } = "auto";
    /// <summary>Opt-in: the daily run plays the fancy chess set (a lost game costs 10 adventures).</summary>
    public bool DailyPlayChess { get; set; }

    /// <summary>Legacy starred locations (migrated into <see cref="FavoriteLocationsByAccount"/> when per-account lists are absent).</summary>
    public List<string> FavoriteLocations { get; set; } = new();
    /// <summary>Legacy recently used locations (migrated into <see cref="RecentLocationsByAccount"/> when per-account lists are absent).</summary>
    public List<string> RecentLocations { get; set; } = new();
    /// <summary>Per-account starred locations of the Adventure tab's location picker, keyed by <see cref="AccountRole"/> name.</summary>
    public Dictionary<string, List<string>> FavoriteLocationsByAccount { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per-account recently used locations, newest first (at most <see cref="LocationPickerViewModel.RecentLimit"/>).</summary>
    public Dictionary<string, List<string>> RecentLocationsByAccount { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> GetFavoriteLocations(AccountRole role)
        => FavoriteLocationsByAccount.TryGetValue(role.ToString(), out var list) ? list : Array.Empty<string>();

    public void SetFavoriteLocations(AccountRole role, IEnumerable<string> ids)
        => FavoriteLocationsByAccount[role.ToString()] = NormalizeLocationIds(ids, LocationPickerViewModel.FavoriteLimit);

    public IReadOnlyList<string> GetRecentLocations(AccountRole role)
        => RecentLocationsByAccount.TryGetValue(role.ToString(), out var list) ? list : Array.Empty<string>();

    public void SetRecentLocations(AccountRole role, IEnumerable<string> ids)
        => RecentLocationsByAccount[role.ToString()] = NormalizeLocationIds(ids, LocationPickerViewModel.RecentLimit);

    internal static List<string> NormalizeLocationIds(IEnumerable<string>? ids, int limit)
        => (ids ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();

    public static string SkipKey(string role, string step) => $"{role}|{step}";

    public bool IsSkipped(string role, string step, DateOnly today)
        => SkippedSteps.TryGetValue(SkipKey(role, step), out var d)
           && string.Equals(d, today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    public void SkipToday(string role, string step, DateOnly today)
    {
        var text = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        // Forget older days so the file does not grow.
        foreach (var key in SkippedSteps.Where(kv => kv.Value != text).Select(kv => kv.Key).ToList())
            SkippedSteps.Remove(key);
        SkippedSteps[SkipKey(role, step)] = text;
    }

    public void UnskipToday(string role, string step) => SkippedSteps.Remove(SkipKey(role, step));

    /// <summary>Adds or merges an entry; false when the list is full or the id is invalid.</summary>
    public static bool AddConsumable(List<DailyConsumable> list, int itemId, string name, int quantity)
    {
        if (itemId <= 0) return false;
        quantity = Math.Clamp(quantity, 1, MaxConsumableQuantity);
        var at = list.FindIndex(x => x.ItemId == itemId);
        if (at >= 0) { list[at] = list[at] with { Quantity = quantity, Name = string.IsNullOrWhiteSpace(name) ? list[at].Name : name.Trim() }; return true; }
        if (list.Count >= MaxConsumableEntries) return false;
        list.Add(new DailyConsumable(itemId, string.IsNullOrWhiteSpace(name) ? $"Item {itemId}" : name.Trim(), quantity));
        return true;
    }

    public static SettingDefinition Definition(string key) => Definitions.First(d => d.Key == key);

    public double Get(string key)
    {
        var d = Definition(key);
        return Numbers.TryGetValue(key, out var v) ? Clamp(d, v) : d.Default;
    }

    public void Set(string key, double value) => Numbers[key] = Clamp(Definition(key), value);

    public static double Clamp(SettingDefinition d, double v)
        => double.IsNaN(v) || double.IsInfinity(v) ? d.Default : Math.Min(d.Max, Math.Max(d.Min, v));

    public TimeSpan CacheDuration => TimeSpan.FromMinutes(Get("cacheMinutes"));
    public TimeSpan MaxStale
    {
        get
        {
            var stale = TimeSpan.FromHours(Get("maxStaleHours"));
            return stale < CacheDuration ? CacheDuration : stale;
        }
    }

    /// <summary>Effective KoL interval: environment variable wins, then settings; floor 1 s.</summary>
    public EffectiveSetting EffectiveKolInterval(Func<string, string?>? env = null)
        => Effective("kolIntervalSeconds", LimiterEnv.ActionInterval, env);

    public EffectiveSetting EffectivePricegunInterval(Func<string, string?>? env = null)
        => Effective("pricegunIntervalSeconds", LimiterEnv.PricegunInterval, env);

    private EffectiveSetting Effective(string key, string variable, Func<string, string?>? env)
    {
        var raw = (env ?? Environment.GetEnvironmentVariable)(variable);
        var over = LimiterEnv.IsEnvironmentOverride(raw);
        var span = LimiterEnv.EffectiveInterval(TimeSpan.FromSeconds(Get(key)), raw);
        return new EffectiveSetting(span.TotalSeconds, over, over ? variable : null);
    }

    /// <summary>
    /// Lane limits for the library: preset (environment wins over settings), then explicitly set numbers, then
    /// environment values; clamped like 0.4 (actions 1 s .. 60 s, reads at least 200 ms, 1..4 parallel, 1..5 per second).
    /// The library applies them when the desktop creates its client, so a change takes effect after a restart.
    /// </summary>
    public LimiterOptions ToLimiterOptions(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var browserLike = string.Equals((env(LimiterEnv.Preset) ?? LimiterPreset)?.Trim(), "browser-like", StringComparison.OrdinalIgnoreCase);
        var action = LimiterEnv.EffectiveInterval(TimeSpan.FromSeconds(Get("kolIntervalSeconds")), env(LimiterEnv.ActionInterval));
        var read = browserLike ? TimeSpan.FromMilliseconds(400) : TimeSpan.FromSeconds(1);
        var concurrency = browserLike ? 3 : 2;
        double perSecond = browserLike ? 4 : 2;
        if (Numbers.ContainsKey("kolReadIntervalSeconds")) read = TimeSpan.FromSeconds(Get("kolReadIntervalSeconds"));
        if (Numbers.ContainsKey("kolReadConcurrency")) concurrency = (int)Get("kolReadConcurrency");
        if (Numbers.ContainsKey("kolMaxPerSecond")) perSecond = Get("kolMaxPerSecond");
        if (LimiterEnv.Number(env(LimiterEnv.ReadInterval)) is { } ms) read = TimeSpan.FromMilliseconds(ms);
        if (LimiterEnv.Number(env(LimiterEnv.ReadConcurrency)) is { } c) concurrency = (int)c;
        if (LimiterEnv.Number(env(LimiterEnv.MaxPerSecond)) is { } m) perSecond = Math.Max(m, 1); // the environment cannot switch the cap off
        return new LimiterOptions
        {
            ActionInterval = action,
            ReadInterval = read < LimiterEnv.MinimumReadInterval ? LimiterEnv.MinimumReadInterval : read > LimiterEnv.MaximumInterval ? LimiterEnv.MaximumInterval : read,
            ReadConcurrency = Math.Clamp(concurrency, 1, 4),
            MaxPerSecond = double.IsNaN(perSecond) ? 2 : perSecond == 0 ? 0 : Math.Clamp(perSecond, 1, 5)
        };
    }
}

/// <summary>The 0.4 limiter environment knobs (the library no longer reads them; the desktop translates them).</summary>
public static class LimiterEnv
{
    public const string Preset = "KOLIBRI_LIMITER_PRESET";
    public const string ActionInterval = "KOLIBRI_MIN_REQUEST_INTERVAL_MS";
    public const string ReadInterval = "KOLIBRI_READ_INTERVAL_MS";
    public const string ReadConcurrency = "KOLIBRI_READ_CONCURRENCY";
    public const string MaxPerSecond = "KOLIBRI_MAX_REQUESTS_PER_SECOND";
    public const string PricegunInterval = "KOLIBRI_PRICEGUN_MIN_REQUEST_INTERVAL_MS";

    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MinimumReadInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(2);

    public static bool IsEnvironmentOverride(string? environmentValue)
        => double.TryParse(environmentValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);

    /// <summary>Environment (milliseconds) wins over the configured value; clamped to 1 s .. 60 s.</summary>
    public static TimeSpan EffectiveInterval(TimeSpan configured, string? environmentValue)
    {
        if (IsEnvironmentOverride(environmentValue)) return ResolveInterval(environmentValue);
        return configured < MinimumInterval ? MinimumInterval : configured > MaximumInterval ? MaximumInterval : configured;
    }

    public static TimeSpan ResolveInterval(string? milliseconds)
    {
        if (!double.TryParse(milliseconds, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms))
            return DefaultInterval;
        var value = TimeSpan.FromMilliseconds(ms);
        return value < MinimumInterval ? MinimumInterval : value > MaximumInterval ? MaximumInterval : value;
    }

    internal static double? Number(string? text)
        => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
           && !double.IsNaN(v) && !double.IsInfinity(v) ? v : null;
}

/// <summary>Reads and writes <see cref="DesktopSettings"/> as JSON; tolerant of missing files and bad values.</summary>
public sealed class DesktopSettingsStore
{
    private static readonly JsonSerializerOptions Write = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public DesktopSettingsStore(string? path = null) => Path = path ?? DefaultPath();

    public string Path { get; }

    public static string DefaultPath()
    {
        var root = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(root))
            root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return System.IO.Path.Combine(root, "KoLibri", "desktop-settings.json");
    }

    public DesktopSettings Load()
    {
        var settings = new DesktopSettings();
        try
        {
            if (!File.Exists(Path)) return settings;
            if (JsonNode.Parse(File.ReadAllText(Path)) is not JsonObject root) return settings;
            settings.DefaultAccount = Str(root, "defaultAccount");
            settings.ReloginAutomatically = Bool(root, "reloginAutomatically", settings.ReloginAutomatically);
            settings.PricegunDisplay = Bool(root, "pricegunDisplay", settings.PricegunDisplay);
            settings.DailyDefaults = Bool(root, "dailyDefaults", settings.DailyDefaults);
            settings.OptionalTools = Bool(root, "optionalTools", settings.OptionalTools);
            settings.ExperimentalTools = Bool(root, "experimentalTools", settings.ExperimentalTools);
            if (Str(root, "theme") is "Light" or "Dark" or "System") settings.Theme = Str(root, "theme")!;
            settings.BoozeItems = Consumables(root, "boozeItems");
            settings.SpleenItems = Consumables(root, "spleenItems");
            settings.DailyCargoPockets = Str(root, "dailyCargoPockets") ?? "";
            settings.DailyPlayChess = Bool(root, "dailyPlayChess", false);
            // Settings from before the mode existed: a saved list means "list", otherwise the new default "auto".
            settings.DailyCargoMode = Str(root, "dailyCargoMode") is "auto" or "list" or "off"
                ? Str(root, "dailyCargoMode")!
                : string.IsNullOrWhiteSpace(settings.DailyCargoPockets) ? "auto" : "list";
            if (root["skippedSteps"] is JsonObject skips)
                foreach (var (k, v) in skips)
                    if (v is JsonValue sv && sv.TryGetValue<string>(out var day) && !string.IsNullOrWhiteSpace(day))
                        settings.SkippedSteps[k] = day;
            if (root["numbers"] is JsonObject numbers)
                foreach (var d in DesktopSettings.Definitions)
                    if (numbers[d.Key] is JsonValue v && v.TryGetValue<double>(out var n))
                        settings.Set(d.Key, n);
            if (root["combat"] is JsonObject combat)
            {
                try
                {
                    var loadedCombat = combat.Deserialize<DesktopCombatSettings>(Write) ?? new();
                    if (string.IsNullOrWhiteSpace(loadedCombat.MoodProfile))
                        loadedCombat = loadedCombat with { MoodProfile = "default" };
                    settings.Combat = loadedCombat;
                }
                catch (JsonException) { /* Keep the other settings if this section is malformed. */ }
            }
            settings.FavoriteLocations = Strings(root, "favoriteLocations", LocationPickerViewModel.FavoriteLimit);
            settings.RecentLocations = Strings(root, "recentLocations", LocationPickerViewModel.RecentLimit);
            var migrationRole = Enum.TryParse<AccountRole>(settings.DefaultAccount, ignoreCase: true, out var defaultRole)
                && Enum.IsDefined(typeof(AccountRole), defaultRole)
                ? defaultRole.ToString()
                : AccountRole.Main.ToString();
            if (root["favoriteLocationsByAccount"] is JsonObject favByAccount)
                settings.FavoriteLocationsByAccount = StringsByAccount(favByAccount, LocationPickerViewModel.FavoriteLimit);
            else if (settings.FavoriteLocations.Count > 0)
                settings.FavoriteLocationsByAccount[migrationRole] = new List<string>(settings.FavoriteLocations);

            if (root["recentLocationsByAccount"] is JsonObject recentByAccount)
                settings.RecentLocationsByAccount = StringsByAccount(recentByAccount, LocationPickerViewModel.RecentLimit);
            else if (settings.RecentLocations.Count > 0)
                settings.RecentLocationsByAccount[migrationRole] = new List<string>(settings.RecentLocations);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new DesktopSettings();
        }
        return settings;
    }

    public void Save(DesktopSettings settings)
    {
        var numbers = new Dictionary<string, double>();
        foreach (var d in DesktopSettings.Definitions) numbers[d.Key] = settings.Get(d.Key);
        var favoriteLocationsByAccount = NormalizeAccountMap(settings.FavoriteLocationsByAccount, LocationPickerViewModel.FavoriteLimit);
        var recentLocationsByAccount = NormalizeAccountMap(settings.RecentLocationsByAccount, LocationPickerViewModel.RecentLimit);
        var json = JsonSerializer.Serialize(new
        {
            version = DesktopSettings.CurrentVersion,
            defaultAccount = settings.DefaultAccount,
            reloginAutomatically = settings.ReloginAutomatically,
            pricegunDisplay = settings.PricegunDisplay,
            dailyDefaults = settings.DailyDefaults,
            optionalTools = settings.OptionalTools,
            experimentalTools = settings.ExperimentalTools,
            theme = settings.Theme,
            boozeItems = settings.BoozeItems,
            spleenItems = settings.SpleenItems,
            skippedSteps = settings.SkippedSteps,
            dailyCargoPockets = settings.DailyCargoPockets,
            dailyPlayChess = settings.DailyPlayChess,
            dailyCargoMode = settings.DailyCargoMode,
            numbers,
            combat = settings.Combat,
            favoriteLocations = DesktopSettings.NormalizeLocationIds(settings.FavoriteLocations, LocationPickerViewModel.FavoriteLimit),
            recentLocations = DesktopSettings.NormalizeLocationIds(settings.RecentLocations, LocationPickerViewModel.RecentLimit),
            favoriteLocationsByAccount,
            recentLocationsByAccount,
        }, Write);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, Path, overwrite: true);
    }

    private static List<DailyConsumable> Consumables(JsonObject o, string key)
    {
        var list = new List<DailyConsumable>();
        if (o[key] is not JsonArray array) return list;
        foreach (var node in array)
        {
            if (node is not JsonObject e) continue;
            var id = e["itemId"] is JsonValue i && i.TryGetValue<int>(out var n) ? n : 0;
            var name = Str(e, "name") ?? "";
            var qty = e["quantity"] is JsonValue q && q.TryGetValue<int>(out var m) ? m : 1;
            DesktopSettings.AddConsumable(list, id, name, qty);
        }
        return list;
    }

    private static List<string> Strings(JsonObject o, string key, int limit)
        => o[key] is JsonArray array ? CleanStrings(array, limit) : new List<string>();

    private static List<string> CleanStrings(JsonArray array, int limit)
        => array.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Distinct(StringComparer.OrdinalIgnoreCase).Take(limit).ToList();

    private static Dictionary<string, List<string>> StringsByAccount(JsonObject map, int limit)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, node) in map)
        {
            if (string.IsNullOrWhiteSpace(key) || node is not JsonArray array) continue;
            result[key] = CleanStrings(array, limit);
        }
        return result;
    }

    private static Dictionary<string, List<string>> NormalizeAccountMap(Dictionary<string, List<string>>? source, int limit)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return result;
        foreach (var (key, list) in source)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            result[key] = DesktopSettings.NormalizeLocationIds(list, limit);
        }
        return result;
    }

    private static string? Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
    private static bool Bool(JsonObject o, string k, bool d) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : d;
}
