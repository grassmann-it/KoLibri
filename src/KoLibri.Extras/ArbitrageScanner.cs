using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KoLibri.Extras;

/// <summary>Tunable thresholds and relative budget limits for <see cref="ArbitrageScanner"/>.</summary>
public sealed record ArbitrageScanOptions
{
    public const double DefaultMaxRatio = 0.5;
    public const int DefaultMinSales = 8;
    public const double DefaultItemBudgetPercent = 5;
    public const double DefaultDayBudgetPercent = 15;
    public const double DefaultReservePercent = 50;
    public const long DefaultMinProfit = 50_000;
    public const double DefaultMallTaxPercent = 0;
    public const int DefaultReferenceWindowDays = 30;

    /// <summary>Maximum offer-to-reference ratio (0 &lt; value &lt;= 1). Default 0.5 (50%).</summary>
    public double MaxRatio { get; init; } = DefaultMaxRatio;
    /// <summary>Minimum number of qualifying Pricegun sales in the 30-day window (&gt;= 1). Default 8.</summary>
    public int MinSales { get; init; } = DefaultMinSales;
    /// <summary>Optional cap on units bought per item; null defaults to the item's qualifying 30-day sales count.</summary>
    public int? MaxUnitsPerItem { get; init; }
    /// <summary>Per-item spend cap as a percentage of start Meat (0 &lt; value &lt;= 100). Default 5.</summary>
    public double ItemBudgetPercent { get; init; } = DefaultItemBudgetPercent;
    /// <summary>Per-KoL-day spend cap as a percentage of day-start Meat (0 &lt; value &lt;= 100). Default 15.</summary>
    public double DayBudgetPercent { get; init; } = DefaultDayBudgetPercent;
    /// <summary>Meat reserve as a percentage of start Meat (0 &lt;= value &lt; 100). Default 50.</summary>
    public double ReservePercent { get; init; } = DefaultReservePercent;
    /// <summary>Minimum absolute expected profit per item and run (&gt;= 0). Default 50,000 Meat.</summary>
    public long MinProfit { get; init; } = DefaultMinProfit;
    /// <summary>Mall tax percentage subtracted from the resale reference (0 &lt;= value &lt;= 50). Default 0.</summary>
    public double MallTaxPercent { get; init; } = DefaultMallTaxPercent;
    /// <summary>Number of trailing days considered from Pricegun sales (&gt;= 1). Default 30.</summary>
    public int ReferenceWindowDays { get; init; } = DefaultReferenceWindowDays;

    public void Validate()
    {
        if (!double.IsFinite(MaxRatio) || MaxRatio <= 0 || MaxRatio > 1)
            throw new ArgumentOutOfRangeException(nameof(MaxRatio), MaxRatio, "MaxRatio must be in (0, 1].");
        if (MinSales < 1)
            throw new ArgumentOutOfRangeException(nameof(MinSales), MinSales, "MinSales must be at least 1.");
        if (MaxUnitsPerItem is < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxUnitsPerItem), MaxUnitsPerItem, "MaxUnitsPerItem must be at least 1.");
        if (!double.IsFinite(ItemBudgetPercent) || ItemBudgetPercent <= 0 || ItemBudgetPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(ItemBudgetPercent), ItemBudgetPercent, "ItemBudgetPercent must be in (0, 100].");
        if (!double.IsFinite(DayBudgetPercent) || DayBudgetPercent <= 0 || DayBudgetPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(DayBudgetPercent), DayBudgetPercent, "DayBudgetPercent must be in (0, 100].");
        if (!double.IsFinite(ReservePercent) || ReservePercent < 0 || ReservePercent >= 100)
            throw new ArgumentOutOfRangeException(nameof(ReservePercent), ReservePercent, "ReservePercent must be in [0, 100).");
        if (MinProfit < 0)
            throw new ArgumentOutOfRangeException(nameof(MinProfit), MinProfit, "MinProfit must be at least 0.");
        if (!double.IsFinite(MallTaxPercent) || MallTaxPercent < 0 || MallTaxPercent > ArbitrageLimits.MaxMallTaxPercent)
            throw new ArgumentOutOfRangeException(nameof(MallTaxPercent), MallTaxPercent,
                string.Create(CultureInfo.InvariantCulture, $"MallTaxPercent must be in [0, {ArbitrageLimits.MaxMallTaxPercent:0.##}]."));
        if (ReferenceWindowDays < 1)
            throw new ArgumentOutOfRangeException(nameof(ReferenceWindowDays), ReferenceWindowDays, "ReferenceWindowDays must be at least 1.");
    }
}

/// <summary>Parses and loads optional scan watchlists (one positive KoL item id per line, '#' comments and blank lines ignored).</summary>
public static class ArbitrageWatchlist
{
    public const string DefaultFileName = "scan-watchlist.txt";

    /// <summary>
    /// Parses item ids from lines, ignoring blank lines and '#' comments (both full-line and trailing).
    /// Preserves order and removes duplicates. Rejects invalid non-empty lines with <see cref="ArgumentException"/>.
    /// </summary>
    public static IReadOnlyList<int> Parse(IEnumerable<string> lines, string? sourceName = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var ids = new List<int>();
        var seen = new HashSet<int>();
        var lineNumber = 0;
        foreach (var raw in lines)
        {
            lineNumber++;
            if (raw is null) continue;
            var commentStart = raw.IndexOf('#');
            var text = (commentStart >= 0 ? raw[..commentStart] : raw).Trim();
            if (text.Length == 0) continue;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                var where = string.IsNullOrWhiteSpace(sourceName) ? $"line {lineNumber}" : $"'{sourceName}' line {lineNumber}";
                throw new ArgumentException($"Invalid watchlist entry '{text}' at {where}: expected a positive integer KoL item id. Nothing was sent.");
            }
            if (seen.Add(id)) ids.Add(id);
        }
        return ids;
    }

    public static IReadOnlyList<int> LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new ArgumentException($"Watchlist file not found: '{path}'. Nothing was sent.");
        return Parse(File.ReadLines(path), path);
    }

    /// <summary>
    /// Loads <paramref name="explicitPath"/> (must exist when given) or the default <c>scan-watchlist.txt</c>
    /// inside <paramref name="stateDirectory"/> when present.
    /// </summary>
    public static (IReadOnlyList<int> ItemIds, string? SourcePath) LoadOptional(string? explicitPath, string stateDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return (LoadFile(explicitPath), Path.GetFullPath(explicitPath));
        var fallback = Path.Combine(stateDirectory, DefaultFileName);
        if (!File.Exists(fallback))
            return (Array.Empty<int>(), null);
        return (LoadFile(fallback), Path.GetFullPath(fallback));
    }
}

/// <summary>
/// Persists the account's day-start Meat per KoL game day (03:30 UTC rollover, matching <see cref="FileSpendLedger"/>)
/// in <c>arbitrage-day-meat.json</c>. Read-only runs read without creating or modifying the file; only live executions persist.
/// </summary>
public sealed class ArbitrageDayMeatStore
{
    public const string DefaultFileName = "arbitrage-day-meat.json";
    public const int DefaultLockTimeoutMs = 10_000, MinLockTimeoutMs = 100, MaxLockTimeoutMs = 60_000;
    private const long LedgerBlockedThreshold = long.MaxValue / 8;

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lockTimeout;

    public ArbitrageDayMeatStore(string? path, TimeProvider? clock = null, int lockTimeoutMs = DefaultLockTimeoutMs)
    {
        if (lockTimeoutMs is < MinLockTimeoutMs or > MaxLockTimeoutMs)
            throw new ArgumentOutOfRangeException(nameof(lockTimeoutMs),
                $"The lock timeout must be {MinLockTimeoutMs}..{MaxLockTimeoutMs} ms.");
        _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        _clock = clock ?? TimeProvider.System;
        _lockTimeout = TimeSpan.FromMilliseconds(lockTimeoutMs);
    }

    /// <summary>The KoL game day rolls over at 03:30 UTC (20:30 Arizona), identical to <see cref="FileSpendLedger"/>.</summary>
    public static string KolGameDay(DateTimeOffset utcNow)
        => utcNow.UtcDateTime.AddMinutes(-210).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public string CurrentGameDay => KolGameDay(_clock.GetUtcNow());

    /// <summary>
    /// Returns today's stored day-start Meat for <paramref name="account"/> if recorded; otherwise computes
    /// <c>startMeat + countedToday</c> and persists it only when <paramref name="persist"/> is true.
    /// Fails closed with <see cref="InvalidOperationException"/> when an existing file is corrupt, unreadable,
    /// or its cross-process lock cannot be acquired during persistence.
    /// </summary>
    public long GetOrRecord(string account, long startMeat, long countedToday, bool persist)
    {
        var normalizedAccount = NormalizeAccount(account);
        var safeStartMeat = Math.Max(0, startMeat);
        var safeCounted = countedToday <= 0 || countedToday >= LedgerBlockedThreshold ? 0 : countedToday;

        lock (_gate)
        {
            FileStream? fileLock = null;
            try
            {
                if (persist && _path is not null)
                    fileLock = AcquireLock();

                var nowUtc = _clock.GetUtcNow();
                var today = KolGameDay(nowUtc);
                var key = $"{normalizedAccount}:{today}";

                var entries = ReadEntries();
                if (entries.TryGetValue(key, out var stored))
                    return stored;

                var computed = checked(safeStartMeat + safeCounted);
                if (persist && _path is not null)
                {
                    entries[key] = computed;
                    PruneOldEntries(entries, nowUtc);
                    WriteEntries(entries);
                }
                return computed;
            }
            finally
            {
                fileLock?.Dispose();
            }
        }
    }

    private static string NormalizeAccount(string account)
        => string.IsNullOrWhiteSpace(account) ? "default" : account.Trim().ToLowerInvariant();

    private FileStream AcquireLock()
    {
        var lockPath = _path + ".lock";
        try { Directory.CreateDirectory(Path.GetDirectoryName(_path!)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The day-meat store folder is not usable: {ex.Message}", ex);
        }

        var sw = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (sw.Elapsed < _lockTimeout)
            {
                Thread.Sleep(25);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"The day-meat store lock '{lockPath}' could not be acquired: {ex.Message}", ex);
            }
        }
    }

    private Dictionary<string, long> ReadEntries()
    {
        if (_path is null || !File.Exists(_path))
            return new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var text = File.ReadAllText(_path);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"Day-meat store '{_path}' is invalid: top-level JSON must be an object. Fix or remove the file before continuing.");

            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(prop.Name)
                    || prop.Value.ValueKind != JsonValueKind.Number
                    || !prop.Value.TryGetInt64(out var amount)
                    || amount < 0)
                {
                    throw new InvalidOperationException($"Day-meat store '{_path}' contains an invalid entry '{prop.Name}'. Fix or remove the file before continuing.");
                }
                result[prop.Name] = amount;
            }
            return result;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Day-meat store '{_path}' could not be read: {ex.Message} Fix or remove the file before continuing.", ex);
        }
    }

    private static void PruneOldEntries(Dictionary<string, long> entries, DateTimeOffset utcNow)
    {
        var cutoff = DateOnly.ParseExact(KolGameDay(utcNow.AddDays(-7)), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var key in entries.Keys.ToArray())
        {
            var colon = key.LastIndexOf(':');
            if (colon < 0 || colon + 1 >= key.Length) continue;
            if (DateOnly.TryParseExact(key[(colon + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && day < cutoff)
                entries.Remove(key);
        }
    }

    private void WriteEntries(Dictionary<string, long> entries)
    {
        if (_path is null) return;
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $"{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Day-meat store '{_path}' could not be written: {ex.Message}", ex);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
            }
        }
    }
}

public sealed record ArbitrageScanBudgets(
    long ItemBudgetMeat,
    long DayBudgetMeat,
    long SpentToday,
    long RemainingDayBudget,
    long ReserveMeat);

public sealed record ArbitrageScanUniverseEntry(int ItemId, string? Name = null);

public sealed record ArbitrageScanItemInput(
    int ItemId,
    string? Name,
    MallOffers Offers,
    PriceHistory? History);

public sealed record ArbitrageScanItemResult
{
    public required int ItemId { get; init; }
    public required string Name { get; init; }
    public long? Floor { get; init; }
    public int Sales30d { get; init; }
    public long? Reference30d { get; init; }
    public double? Ratio { get; init; }
    public bool Qualifies { get; init; }
    public int PlannedUnits { get; init; }
    public long PlannedCost { get; init; }
    public long ExpectedProfit { get; init; }
    public string? SkipReason { get; init; }
    public ItemArbitragePlan? Plan { get; init; }

    [JsonIgnore]
    internal long? BuyCeiling { get; init; }
    [JsonIgnore]
    internal int MaxUnitsForItem { get; init; }
    [JsonIgnore]
    internal IReadOnlyList<MallOffer>? MallOffersSnapshot { get; init; }
}

public sealed record ArbitrageScanSkippedItem(int ItemId, string Reason);

public sealed record ArbitrageScanReport(
    long StartMeat,
    long DayStartMeat,
    ArbitrageScanBudgets Budgets,
    ArbitrageScanOptions Settings,
    int UniverseCount,
    IReadOnlyList<ArbitrageScanItemResult> Items,
    IReadOnlyList<ArbitrageScanItemResult> Hits)
{
    public IReadOnlyList<ArbitrageScanSkippedItem> Skipped { get; init; } = Array.Empty<ArbitrageScanSkippedItem>();
}

/// <summary>
/// Scans a universe of items (own shop + optional watchlist) against live Mall offers and the trailing 30-day
/// Pricegun median (excluding lure sales at or below the cheapest competitor price), then plans bounded buys
/// using <see cref="ItemArbitragePlanner"/>.
/// </summary>
public static class ArbitrageScanner
{
    /// <summary>
    /// Computes the trailing N-day Pricegun reference median, excluding sales priced at or below
    /// <paramref name="cheapestOfferPrice"/> so recurring lure listings (e.g., 1/day at 100 Meat) cannot skew the median.
    /// Each <see cref="PricePoint"/> in <see cref="PriceHistory"/> represents one Pricegun sale transaction
    /// (<c>At</c>, <c>Price</c>, <c>Volume</c> &gt;= 1). We count qualifying transactions (<c>Volume &gt; 0</c>)
    /// rather than summing raw quantities so a single bulk purchase cannot satisfy <c>--min-sales</c> on its own,
    /// and take the median across those qualifying transaction prices.
    /// </summary>
    public static (int Sales30d, long? Reference30d) ComputeReference30d(
        PriceHistory? history,
        long cheapestOfferPrice,
        DateTimeOffset nowUtc,
        int windowDays = ArbitrageScanOptions.DefaultReferenceWindowDays)
    {
        if (history is null || history.Points.Count == 0)
            return (0, null);

        var cutoff = nowUtc - TimeSpan.FromDays(windowDays);
        var prices = history.Points
            .Where(p => p.Volume > 0 && p.At >= cutoff && p.At <= nowUtc && p.Price > cheapestOfferPrice)
            .Select(p => p.Price)
            .OrderBy(p => p)
            .ToArray();

        if (prices.Length == 0)
            return (0, null);

        var mid = prices.Length / 2;
        var median = prices.Length % 2 == 1
            ? prices[mid]
            : prices[mid - 1] + (prices[mid] - prices[mid - 1]) / 2;
        return (prices.Length, median);
    }

    /// <summary>Combines own shop items with optional watchlist item ids, deduplicating while preserving order.</summary>
    public static IReadOnlyList<ArbitrageScanUniverseEntry> MergeUniverse(
        IEnumerable<ShopListing> ownShopListings,
        IEnumerable<int> watchlistItemIds)
    {
        ArgumentNullException.ThrowIfNull(ownShopListings);
        ArgumentNullException.ThrowIfNull(watchlistItemIds);
        var entries = new List<ArbitrageScanUniverseEntry>();
        var seen = new HashSet<int>();
        foreach (var listing in ownShopListings)
        {
            if (listing.Item.Id > 0 && seen.Add(listing.Item.Id))
            {
                var name = IsUsableItemName(listing.Name, listing.Item.Id) ? listing.Name.Trim() : null;
                entries.Add(new ArbitrageScanUniverseEntry(listing.Item.Id, name));
            }
        }
        foreach (var itemId in watchlistItemIds)
        {
            if (itemId > 0 && seen.Add(itemId))
                entries.Add(new ArbitrageScanUniverseEntry(itemId, null));
        }
        return entries;
    }

    /// <summary>Builds the scan universe from the session's own shop plus watchlist ids.</summary>
    public static async Task<IReadOnlyList<ArbitrageScanUniverseEntry>> BuildUniverseAsync(
        KolibriSession session,
        IReadOnlyList<int> watchlistItemIds,
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(watchlistItemIds);
        var shopListings = await session.Shop.GetListingsAsync(refresh, cancellationToken).ConfigureAwait(false);
        return MergeUniverse(shopListings, watchlistItemIds);
    }

    /// <summary>Reads Mall offers and 30-day Pricegun history sequentially for the universe, then evaluates hits. Read-only.</summary>
    public static async Task<ArbitrageScanReport> ScanAsync(
        KolibriSession session,
        IReadOnlyList<ArbitrageScanUniverseEntry> universe,
        long startMeat,
        long dayStartMeat,
        long spentToday,
        IReadOnlySet<int> ownStoreIds,
        IReadOnlySet<string> ownStoreNames,
        ArbitrageScanOptions? options = null,
        bool refresh = false,
        TimeProvider? clock = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(universe);
        ArgumentNullException.ThrowIfNull(ownStoreIds);
        ArgumentNullException.ThrowIfNull(ownStoreNames);
        options ??= new ArbitrageScanOptions();
        options.Validate();

        var nowUtc = (clock ?? TimeProvider.System).GetUtcNow();
        var inputs = new List<ArbitrageScanItemInput>(universe.Count);
        var skipped = new List<ArbitrageScanSkippedItem>();
        foreach (var entry in universe)
        {
            if (IsUsableItemName(entry.Name, entry.ItemId))
                session.Mall.RememberFallbackItemName(entry.ItemId, entry.Name);

            MallOffers offers;
            try
            {
                offers = await session.Mall.GetOffersAsync(entry.ItemId, refresh, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (Mall.IsUnknownItemNameError(exception))
            {
                skipped.Add(new ArbitrageScanSkippedItem(entry.ItemId, "name unknown"));
                continue;
            }

            var hasCompetitor = offers.Listings.Any(l => IsCompetitorListing(l, ownStoreIds, ownStoreNames));
            PriceHistory? history = null;
            if (hasCompetitor)
                history = await session.Mall.GetPriceHistoryAsync(entry.ItemId, cancellationToken).ConfigureAwait(false);

            var name = IsUsableItemName(entry.Name, entry.ItemId)
                ? entry.Name!.Trim()
                : !string.IsNullOrWhiteSpace(offers.Name)
                    ? offers.Name
                    : entry.ItemId.ToString(CultureInfo.InvariantCulture);

            inputs.Add(new ArbitrageScanItemInput(entry.ItemId, name, offers, history));
        }

        var report = Evaluate(inputs, startMeat, dayStartMeat, spentToday, ownStoreIds, ownStoreNames, options, nowUtc);
        return report with
        {
            UniverseCount = universe.Count,
            Skipped = skipped
        };
    }

    private static bool IsUsableItemName(string? name, int itemId)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return !string.Equals(name.Trim(), itemId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>Pure deterministic evaluation of scanned Mall offers and Pricegun histories (no I/O).</summary>
    public static ArbitrageScanReport Evaluate(
        IReadOnlyList<ArbitrageScanItemInput> universe,
        long startMeat,
        long dayStartMeat,
        long spentToday,
        IReadOnlySet<int> ownStoreIds,
        IReadOnlySet<string> ownStoreNames,
        ArbitrageScanOptions? options = null,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(universe);
        ArgumentNullException.ThrowIfNull(ownStoreIds);
        ArgumentNullException.ThrowIfNull(ownStoreNames);
        options ??= new ArbitrageScanOptions();
        options.Validate();

        var utcNow = nowUtc ?? DateTimeOffset.UtcNow;
        var safeStartMeat = Math.Max(0, startMeat);
        var safeDayStartMeat = Math.Max(0, dayStartMeat);
        var safeSpentToday = Math.Max(0, spentToday);

        var itemBudgetMeat = (long)Math.Floor(safeStartMeat * (options.ItemBudgetPercent / 100.0));
        var dayBudgetMeat = (long)Math.Floor(safeDayStartMeat * (options.DayBudgetPercent / 100.0));
        var remainingDayBudget = Math.Max(0, dayBudgetMeat - safeSpentToday);
        var reserveMeat = (long)Math.Ceiling(safeStartMeat * (options.ReservePercent / 100.0));
        var budgets = new ArbitrageScanBudgets(itemBudgetMeat, dayBudgetMeat, safeSpentToday, remainingDayBudget, reserveMeat);

        var ownStoreIdStrings = ownStoreIds.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        var results = new ArbitrageScanItemResult[universe.Count];
        var candidates = new List<(int Index, ArbitrageScanItemInput Input, string Name, long Floor, int Sales30d, long Reference30d, double Ratio, long BuyCeiling, IReadOnlyList<MallOffer> Offers)>();

        for (var i = 0; i < universe.Count; i++)
        {
            var input = universe[i];
            var name = !string.IsNullOrWhiteSpace(input.Name)
                ? input.Name
                : !string.IsNullOrWhiteSpace(input.Offers.Name)
                    ? input.Offers.Name
                    : input.ItemId.ToString(CultureInfo.InvariantCulture);

            var competitors = input.Offers.Listings
                .Where(l => IsCompetitorListing(l, ownStoreIds, ownStoreNames))
                .ToArray();

            if (competitors.Length == 0)
            {
                results[i] = new ArbitrageScanItemResult
                {
                    ItemId = input.ItemId,
                    Name = name,
                    SkipReason = "NoCompetitorOffers"
                };
                continue;
            }

            var floor = competitors.Min(l => l.UnitPrice);
            if (input.History is null || input.History.Points.Count == 0)
            {
                results[i] = new ArbitrageScanItemResult
                {
                    ItemId = input.ItemId,
                    Name = name,
                    Floor = floor,
                    SkipReason = "NoPriceHistory"
                };
                continue;
            }

            var (sales30d, reference30d) = ComputeReference30d(input.History, floor, utcNow, options.ReferenceWindowDays);
            if (sales30d < options.MinSales || reference30d is null || reference30d.Value <= 0)
            {
                results[i] = new ArbitrageScanItemResult
                {
                    ItemId = input.ItemId,
                    Name = name,
                    Floor = floor,
                    Sales30d = sales30d,
                    Reference30d = reference30d,
                    Ratio = reference30d is > 0 ? (double)floor / reference30d.Value : null,
                    SkipReason = "TooFewSales"
                };
                continue;
            }

            var ratio = (double)floor / reference30d.Value;
            var buyCeiling = (long)Math.Floor(reference30d.Value * options.MaxRatio);
            if (buyCeiling < 1 || floor > buyCeiling)
            {
                results[i] = new ArbitrageScanItemResult
                {
                    ItemId = input.ItemId,
                    Name = name,
                    Floor = floor,
                    Sales30d = sales30d,
                    Reference30d = reference30d,
                    Ratio = ratio,
                    SkipReason = "AboveMaxRatio"
                };
                continue;
            }

            var mappedOffers = input.Offers.Listings.Select(MallOffer.From).ToArray();
            candidates.Add((i, input, name, floor, sales30d, reference30d.Value, ratio, buyCeiling, mappedOffers));
        }

        // Allocate remaining daily budget and projected Meat to the strongest discounts first.
        var projectedMeat = safeStartMeat;
        var projectedRemainingDayBudget = remainingDayBudget;
        foreach (var c in candidates
            .OrderBy(c => c.Ratio)
            .ThenByDescending(c => c.Reference30d - c.Floor)
            .ThenBy(c => c.Input.ItemId))
        {
            var maxUnits = Math.Max(1, options.MaxUnitsPerItem ?? c.Sales30d);
            var (plan, skipReason) = PlanCandidate(
                c.Input.ItemId, c.Name, c.Offers, c.Reference30d, c.BuyCeiling,
                itemBudgetMeat, projectedRemainingDayBudget, projectedMeat, reserveMeat, maxUnits,
                ownStoreIdStrings, ownStoreNames, options);

            if (plan is null || !plan.HasWork)
            {
                results[c.Index] = new ArbitrageScanItemResult
                {
                    ItemId = c.Input.ItemId,
                    Name = c.Name,
                    Floor = c.Floor,
                    Sales30d = c.Sales30d,
                    Reference30d = c.Reference30d,
                    Ratio = c.Ratio,
                    Qualifies = false,
                    SkipReason = skipReason ?? "NoEligibleOffers",
                    Plan = plan,
                    BuyCeiling = c.BuyCeiling,
                    MaxUnitsForItem = maxUnits,
                    MallOffersSnapshot = c.Offers
                };
                continue;
            }

            if (plan.TotalExpectedProfit < options.MinProfit)
            {
                results[c.Index] = new ArbitrageScanItemResult
                {
                    ItemId = c.Input.ItemId,
                    Name = c.Name,
                    Floor = c.Floor,
                    Sales30d = c.Sales30d,
                    Reference30d = c.Reference30d,
                    Ratio = c.Ratio,
                    Qualifies = false,
                    PlannedUnits = plan.TotalUnits,
                    PlannedCost = plan.TotalCost,
                    ExpectedProfit = plan.TotalExpectedProfit,
                    SkipReason = "BelowMinProfit",
                    Plan = plan,
                    BuyCeiling = c.BuyCeiling,
                    MaxUnitsForItem = maxUnits,
                    MallOffersSnapshot = c.Offers
                };
                continue;
            }

            results[c.Index] = new ArbitrageScanItemResult
            {
                ItemId = c.Input.ItemId,
                Name = c.Name,
                Floor = c.Floor,
                Sales30d = c.Sales30d,
                Reference30d = c.Reference30d,
                Ratio = c.Ratio,
                Qualifies = true,
                PlannedUnits = plan.TotalUnits,
                PlannedCost = plan.TotalCost,
                ExpectedProfit = plan.TotalExpectedProfit,
                SkipReason = null,
                Plan = plan,
                BuyCeiling = c.BuyCeiling,
                MaxUnitsForItem = maxUnits,
                MallOffersSnapshot = c.Offers
            };

            projectedMeat = Math.Max(0, projectedMeat - plan.TotalCost);
            projectedRemainingDayBudget = Math.Max(0, projectedRemainingDayBudget - plan.TotalCost);
        }

        var hits = results
            .Where(r => r.Qualifies)
            .OrderBy(r => r.Ratio ?? double.MaxValue)
            .ThenByDescending(r => r.ExpectedProfit)
            .ThenBy(r => r.ItemId)
            .ToArray();

        return new ArbitrageScanReport(safeStartMeat, safeDayStartMeat, budgets, options, universe.Count, results, hits);
    }

    /// <summary>
    /// Re-plans a qualifying hit right before live execution against fresh live Meat and the current remaining
    /// daily budget, preserving the per-item budget cap, reserve, and minimum profit threshold.
    /// </summary>
    public static ItemArbitragePlan? ReplanForExecution(
        ArbitrageScanItemResult hit,
        long itemBudgetMeat,
        long remainingDayBudget,
        long liveMeat,
        long reserveMeat,
        IReadOnlySet<string> ownStoreIdStrings,
        IReadOnlySet<string> ownStoreNames,
        ArbitrageScanOptions options)
    {
        ArgumentNullException.ThrowIfNull(hit);
        ArgumentNullException.ThrowIfNull(options);
        if (!hit.Qualifies || hit.Reference30d is not { } reference30d || hit.BuyCeiling is not { } buyCeiling || hit.MallOffersSnapshot is null)
            return null;

        var maxUnits = Math.Max(1, hit.MaxUnitsForItem);
        var (plan, _) = PlanCandidate(
            hit.ItemId, hit.Name, hit.MallOffersSnapshot, reference30d, buyCeiling,
            itemBudgetMeat, remainingDayBudget, liveMeat, reserveMeat, maxUnits,
            ownStoreIdStrings, ownStoreNames, options);

        if (plan is null || !plan.HasWork || plan.TotalExpectedProfit < options.MinProfit)
            return null;
        return plan;
    }

    private static (ItemArbitragePlan? Plan, string? SkipReason) PlanCandidate(
        int itemId,
        string name,
        IReadOnlyList<MallOffer> offers,
        long reference30d,
        long buyCeiling,
        long itemBudgetMeat,
        long remainingDayBudget,
        long currentMeat,
        long reserveMeat,
        int maxUnits,
        IReadOnlySet<string> ownStoreIdStrings,
        IReadOnlySet<string> ownStoreNames,
        ArbitrageScanOptions options)
    {
        var effectiveBudget = Math.Min(itemBudgetMeat, remainingDayBudget);
        if (effectiveBudget <= 0)
            return (null, "BudgetExhausted");

        var spendable = Math.Max(0, currentMeat - reserveMeat);
        if (spendable <= 0)
            return (null, "ReserveReached");

        var plannerBudget = Math.Min(effectiveBudget, ArbitrageLimits.MaxBudget);
        var plannerUnits = Math.Clamp(maxUnits, ArbitrageLimits.MinUnitsPerRun, ArbitrageLimits.MaxUnitsPerRun);

        long plannerMeat;
        long plannerReserve;
        if (reserveMeat <= ArbitrageLimits.MaxMeatReserve)
        {
            plannerMeat = currentMeat;
            plannerReserve = reserveMeat;
        }
        else
        {
            // Keep exact spendable Meat without tripping ArbitrageLimits.MaxMeatReserve on ultra-high balances.
            plannerMeat = spendable;
            plannerReserve = 0;
        }

        var settings = new ItemArbitrageSettings
        {
            ReferencePrice = reference30d,
            MaxPrice = buyCeiling,
            MarginPercent = 0,
            MallTaxPercent = options.MallTaxPercent,
            Budget = plannerBudget,
            MeatReserve = plannerReserve,
            UnitsPerRun = plannerUnits
        };

        var plan = ItemArbitragePlanner.Plan(new ItemArbitrageInputs
        {
            ItemId = itemId,
            ItemName = name,
            Offers = offers,
            MeatAvailable = plannerMeat,
            OwnStoreIds = ownStoreIdStrings,
            OwnStoreNames = ownStoreNames
        }, settings);

        if (plan.HasWork)
            return (plan, null);

        var reason = DeriveSkipReason(plan);
        return (plan, reason);
    }

    private static string DeriveSkipReason(ItemArbitragePlan plan)
    {
        if (plan.Skipped.Any(s => s.Reason == ArbitrageSkipReason.ReserveReached)) return "ReserveReached";
        if (plan.Skipped.Any(s => s.Reason == ArbitrageSkipReason.BudgetExhausted)) return "BudgetExhausted";
        if (plan.Skipped.Any(s => s.Reason == ArbitrageSkipReason.StockUnknown)) return "StockUnknown";
        if (plan.Skipped.Any(s => s.Reason == ArbitrageSkipReason.NoProfit)) return "NoProfit";
        if (plan.Skipped.Any(s => s.Reason == ArbitrageSkipReason.AboveCeiling)) return "AboveMaxRatio";
        return "NoEligibleOffers";
    }

    private static bool IsCompetitorListing(MallListing listing, IReadOnlySet<int> ownStoreIds, IReadOnlySet<string> ownStoreNames)
    {
        if (listing.UnitPrice <= 0) return false;
        if (listing.Quantity <= 0 && listing.QuantityKnown) return false;
        if (ownStoreIds.Contains(listing.StoreId)) return false;
        if (ownStoreNames.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(listing.StoreName) && ownStoreNames.Contains(listing.StoreName, StringComparer.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(listing.SellerName) && ownStoreNames.Contains(listing.SellerName, StringComparer.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
