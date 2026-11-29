using System.Collections.ObjectModel;
using System.Globalization;
using KoLibri.Desktop.ContextMenus;

namespace KoLibri.Desktop;

/// <summary>
/// The inventory browser: the list of what the account holds, a search box
/// and the category tabs, with a detail pane for the selected row.
///
/// The filtering lives here rather than in the view so the same logic can
/// be tested and reused. The categories mirror KoLmafia's access flags:
/// consumable, gadget, transferable, discardable and the uncategorised
/// remainder.
/// </summary>
public sealed class InventoryViewModel : DesktopViewModel
{
    /// <summary>Null in tests and at design time: loading then shows the signed-out state.</summary>
    private readonly DesktopLiveDataProvider? _provider;
    private readonly AccountRole _role;
    private readonly KoLmafiaCatalog? _catalog;

    private ObservableCollection<DesktopInventoryItem> _allItems = new();
    private DesktopInventoryItem? _selectedItem;
    private string _searchText = string.Empty;
    private string _selectedCategoryId = InventoryFilterCategory.AllId;
    private DateTimeOffset? _loadedAt;

    private readonly ItemClassifier? _classifier;
    private readonly Dictionary<string, MafiaOrganRecord>? _organsById;
    private readonly Dictionary<string, MafiaOrganRecord>? _organsByName;
    private OrganState _organs = OrganState.Unknown;
    private IReadOnlyCollection<string>? _activeEffects;
    private string _actionResult = string.Empty;

    public InventoryViewModel(
        AccountRole role = AccountRole.Main,
        DesktopLiveDataProvider? provider = null,
        KoLmafiaCatalog? catalog = null,
        ItemClassifier? classifier = null)
    {
        _role = role;
        _provider = provider;
        _catalog = catalog;
        _classifier = classifier ?? (catalog is null ? null : new ItemClassifier(catalog));
        if (catalog is not null)
        {
            _organsById = new Dictionary<string, MafiaOrganRecord>(StringComparer.OrdinalIgnoreCase);
            _organsByName = new Dictionary<string, MafiaOrganRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var organ in catalog.Organs)
            {
                var oid = !string.IsNullOrWhiteSpace(organ.ItemId) ? organ.ItemId.Trim() : ExtractBracketedItemId(organ.Name);
                if (!string.IsNullOrWhiteSpace(oid))
                    _organsById.TryAdd(oid, organ);
                if (!string.IsNullOrWhiteSpace(organ.Name))
                    _organsByName.TryAdd(organ.Name.Trim(), organ);
            }
        }
        var categories = BuildCategories(this);
        Categories = new ObservableCollection<DesktopInventoryCategory>(categories);
        SelectedCategory = categories.First(c => c.Id == InventoryFilterCategory.AllId);
    }

    public AccountRole Role => _role;

    /// <summary>Classification of a row; unknown ids (or no catalog) classify as Misc.</summary>
    public ItemClassification Classify(DesktopInventoryItem item)
        => _classifier?.Classify(item.ItemId) ?? new ItemClassification { ItemId = item.ItemId, Name = item.Name };

    /// <summary>Last observed fullness, inebriety and spleen, for the overfill warning.</summary>
    public OrganState Organs
    {
        get => _organs;
        set
        {
            if (SetProperty(ref _organs, value)) OnPropertyChanged(nameof(OrganSummary));
        }
    }

    public string OrganSummary => _organs.Summary;

    /// <summary>Currently active effect names from the live status, or null when status has not been loaded / failed.
    /// Used to warn when Got Milk or Ode to Booze is missing (only when status is loaded).</summary>
    public IReadOnlyCollection<string>? ActiveEffects
    {
        get => _activeEffects;
        set
        {
            _activeEffects = value;
            OnPropertyChanged(nameof(ActiveEffects));
            OnPropertyChanged(nameof(Detail));
        }
    }

    /// <summary>The readable result (or error) of the last inventory action; empty before the first one.</summary>
    public string ActionResult
    {
        get => _actionResult;
        set => SetProperty(ref _actionResult, value);
    }

    /// <summary>The context-menu target: use kind and equip slots come from the item classification,
    /// so a row never offers an action it cannot do.</summary>
    public ItemMenuTarget ToMenuTarget(DesktopInventoryItem item)
    {
        var c = Classify(item);
        return new ItemMenuTarget(item.ItemId, item.Name, item.Quantity,
            InventoryActionPlanner.UseKindOf(c), InventoryActionPlanner.EquipSlotsOf(c));
    }

    /// <summary>The search text. Setting it re-filters the list.</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value)) return;
            ApplyFilter();
        }
    }

    /// <summary>Column the list is sorted by (name, type or count).</summary>
    public InventorySortKey SortKey { get; private set; } = InventorySortKey.Name;

    public bool SortDescending { get; private set; }

    /// <summary>Sorts by a column; choosing the active column again flips the direction.</summary>
    public void SortBy(InventorySortKey key)
    {
        if (key == SortKey) SortDescending = !SortDescending;
        else { SortKey = key; SortDescending = key is InventorySortKey.Count or InventorySortKey.AdventuresPerOrgan; }
        ApplyFilter();
        OnPropertyChanged(nameof(SortKey));
        OnPropertyChanged(nameof(SortDescending));
    }

    /// <summary>The selected category tab.</summary>
    public DesktopInventoryCategory SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (value is null || !SetProperty(ref _selectedCategory, value)) return;
            ApplyFilter();
        }
    }
    private DesktopInventoryCategory _selectedCategory = null!;

    /// <summary>The row whose detail is shown.</summary>
    public DesktopInventoryItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            var previousId = _selectedItem?.ItemId;
            if (!SetProperty(ref _selectedItem, value)) return;
            // A result describes the item it was produced for; a different (or no) selection starts clean.
            if (previousId != value?.ItemId && _actionResult.Length > 0) ActionResult = string.Empty;
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(Detail));
        }
    }

    /// <summary>The filtered, sorted rows.</summary>
    public ObservableCollection<DesktopInventoryItem> Items { get; } = new();

    public ObservableCollection<DesktopInventoryCategory> Categories { get; }

    public bool HasSelection => SelectedItem is not null;

    /// <summary>True when there is nothing to list (not signed in, not loaded, or an empty inventory).</summary>
    public bool IsEmptyState => _signedOut || _loadedAt is null || TotalCount == 0;

    public string EmptyTitle => _signedOut ? "Not signed in"
        : LoadState == DesktopLoadState.Loading ? "Loading…"
        : LoadState == DesktopLoadState.Error ? "Inventory could not be loaded"
        : _loadedAt is null ? "Inventory not loaded" : "Inventory is empty";

    /// <summary>Everything the detail pane shows about the selected row.</summary>
    public DesktopItemDetail? Detail => SelectedItem is null ? null : BuildDetail(SelectedItem);

    private DesktopItemDetail BuildDetail(DesktopInventoryItem item)
    {
        var classification = Classify(item);
        var organ = classification.Organ;
        if (organ == ItemOrgan.None)
        {
            organ = item.KindLabel switch
            {
                "Food" => ItemOrgan.Food,
                "Booze" => ItemOrgan.Drink,
                "Spleen" => ItemOrgan.Spleen,
                _ => ItemOrgan.None
            };
        }
        var organUnit = organ switch
        {
            ItemOrgan.Food => "fullness",
            ItemOrgan.Drink => "inebriety",
            ItemOrgan.Spleen => "spleen",
            _ => null
        };
        var shortUnit = organ switch
        {
            ItemOrgan.Food => "full",
            ItemOrgan.Drink => "drunk",
            ItemOrgan.Spleen => "spleen",
            _ => "organ"
        };
        string? hint = null;
        if (_activeEffects is not null)
        {
            if (organ == ItemOrgan.Food && !_activeEffects.Any(e => string.Equals(e, "Got Milk", StringComparison.OrdinalIgnoreCase)))
                hint = "Hint: Got Milk is not active. Use Milk of Magnesium before eating for bonus adventures.";
            else if (organ == ItemOrgan.Drink && !_activeEffects.Any(e => string.Equals(e, "Ode to Booze", StringComparison.OrdinalIgnoreCase)))
                hint = "Hint: Ode to Booze is not active. Cast The Ode to Booze before drinking (+1 adv/drunk).";
        }

        return new DesktopItemDetail
        {
            ItemId = item.ItemId,
            Name = item.Name,
            Quantity = item.Quantity,
            ImageUrl = item.ImageUrl,
            Uses = item.Uses,
            CheapestMallPrice = item.CheapestMallPrice,
            OrganUnit = organUnit,
            OrganShortUnit = shortUnit,
            OrganSize = item.OrganSize,
            LevelRequired = item.LevelRequired,
            Quality = item.Quality,
            AdventuresMin = item.AdventuresMin,
            AdventuresMax = item.AdventuresMax,
            ConsumableHint = hint
        };
    }

    public DateTimeOffset? LoadedAt
    {
        get => _loadedAt;
        private set
        {
            if (SetProperty(ref _loadedAt, value)) OnPropertyChanged(nameof(LoadedAtText));
        }
    }

    public string LoadedAtText => LoadedAt is { } at
        ? at.ToLocalTime().ToString("HH:mm:ss")
        : "—";

    /// <summary>Total number of distinct rows, before filtering.</summary>
    public int TotalCount => _allItems.Count;

    /// <summary>All loaded inventory items before filtering.</summary>
    public IReadOnlyList<DesktopInventoryItem> AllItems => _allItems;

    /// <summary>Raised whenever a new inventory snapshot is applied.</summary>
    public event EventHandler? SnapshotApplied;

    public string SummaryText => LoadState switch
    {
        DesktopLoadState.Error => ErrorMessage ?? "Inventory could not be loaded.",
        DesktopLoadState.Loading => "Loading inventory…",
        _ when _signedOut => $"Sign in as {_role} under Accounts to see inventory.",
        _ when _loadedAt is null => "Inventory has not been loaded.",
        _ => $"{Items.Count:N0} of {TotalCount:N0} item types" + (IsStale ? " · stale" : "")
    };

    private bool _signedOut;

    /// <summary>Replaces the item set and re-applies the filter. The live
    /// loader calls this; tests use it to drive the view model without a
    /// network.</summary>
    public void ApplySnapshot(IReadOnlyList<DesktopInventoryItem> items, DateTimeOffset? observedAt = null)
    {
        _allItems = new ObservableCollection<DesktopInventoryItem>(items.Select(EnrichItem));
        if (observedAt is { } at) LoadedAt = at;
        ApplyFilter();
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(SummaryText));
        SnapshotApplied?.Invoke(this, EventArgs.Empty);
    }

    private DesktopInventoryItem EnrichItem(DesktopInventoryItem item)
    {
        var classification = Classify(item);
        var kindLabel = !string.IsNullOrEmpty(item.KindLabel) && _classifier is null
            ? item.KindLabel
            : InventoryActionPlanner.Label(classification);
        var organ = classification.Organ;
        var size = item.OrganSize;
        var levelRequired = item.LevelRequired;
        var quality = item.Quality;
        var advMin = item.AdventuresMin;
        var advMax = item.AdventuresMax;

        if (classification.OrganCost is { } cost)
        {
            size = cost.Size ?? size;
            levelRequired = cost.LevelRequired ?? levelRequired;
            quality = cost.Quality ?? quality;
            advMin = cost.AdventuresMin ?? advMin;
            advMax = cost.AdventuresMax ?? advMax;
        }
        else if (TryFindOrganRecord(item, out var organRecord))
        {
            if (organ == ItemOrgan.None)
            {
                organ = organRecord.Kind.ToLowerInvariant() switch
                {
                    "food" => ItemOrgan.Food,
                    "drink" => ItemOrgan.Drink,
                    "spleen" => ItemOrgan.Spleen,
                    _ => ItemOrgan.None
                };
            }
            size = organRecord.Size > 0 ? organRecord.Size : size;
            levelRequired = organRecord.LevelRequired ?? levelRequired;
            quality = organRecord.Quality ?? quality;
            advMin = organRecord.AdventuresMin ?? advMin;
            advMax = organRecord.AdventuresMax ?? advMax;
        }

        if (organ == ItemOrgan.None)
        {
            organ = kindLabel switch
            {
                "Food" => ItemOrgan.Food,
                "Booze" => ItemOrgan.Drink,
                "Spleen" => ItemOrgan.Spleen,
                _ => ItemOrgan.None
            };
        }

        var advText = item.AdventuresPerOrganText;
        if (string.IsNullOrEmpty(advText) && size > 0 && advMin is { } min && advMax is { } max)
        {
            var avg = (min + max) / 2.0;
            var perOrgan = avg / size;
            var unit = organ switch
            {
                ItemOrgan.Food => "full",
                ItemOrgan.Drink => "drunk",
                ItemOrgan.Spleen => "spleen",
                _ => "organ"
            };
            advText = $"{perOrgan.ToString("0.0", CultureInfo.InvariantCulture)} adv/{unit}";
        }

        return item with
        {
            KindLabel = kindLabel,
            OrganSize = size,
            LevelRequired = levelRequired,
            Quality = quality,
            AdventuresMin = advMin,
            AdventuresMax = advMax,
            AdventuresPerOrganText = advText
        };
    }

    private static string? ExtractBracketedItemId(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.TrimStart();
        if (trimmed.Length < 3 || trimmed[0] != '[') return null;
        var close = trimmed.IndexOf(']');
        if (close <= 1) return null;
        var digits = trimmed.AsSpan(1, close - 1);
        foreach (var ch in digits)
            if (ch is < '0' or > '9') return null;
        return digits.ToString();
    }

    private bool IsOrganConsumable(DesktopInventoryItem item)
    {
        if (Classify(item).Organ != ItemOrgan.None) return true;
        return item.KindLabel is "Food" or "Booze" or "Spleen";
    }

    private bool TryFindOrganRecord(DesktopInventoryItem item, out MafiaOrganRecord record)
    {
        if (_organsById is not null && !string.IsNullOrWhiteSpace(item.ItemId)
            && _organsById.TryGetValue(item.ItemId.Trim(), out record!))
            return true;
        if (_organsByName is not null && !string.IsNullOrWhiteSpace(item.Name)
            && _organsByName.TryGetValue(item.Name.Trim(), out record!))
            return true;
        record = null!;
        return false;
    }

    internal void ApplyLiveSnapshot(DesktopInventorySnapshot snapshot)
    {
        _signedOut = !snapshot.HasSession;
        ApplySnapshot(snapshot.Items, snapshot.HasSession ? snapshot.ObservedAt : null);
        LoadState = snapshot.Items.Count == 0
            ? DesktopLoadState.Empty
            : snapshot.IsStale ? DesktopLoadState.Stale : DesktopLoadState.Ready;
        IsStale = snapshot.IsStale;
    }

    /// <summary>Loads the live inventory.</summary>
    public async Task LoadAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        LoadState = DesktopLoadState.Loading;
        try
        {
            var snapshot = _provider is null
                ? new DesktopInventorySnapshot { Role = _role, Items = Array.Empty<DesktopInventoryItem>(), HasSession = false, ObservedAt = DateTimeOffset.UtcNow }
                : await _provider.LoadInventoryAsync(_role, forceRefresh, _catalog, cancellationToken)
                ;
            ApplyLiveSnapshot(snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LoadState = DesktopLoadState.Empty;
            throw;
        }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
            LoadState = DesktopLoadState.Error;
        }
        finally
        {
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(SummaryText));
        }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
        => LoadAsync(forceRefresh: true, cancellationToken);

    private void ApplyFilter()
    {
        var query = SearchText?.Trim() ?? string.Empty;
        var category = SelectedCategory;
        var filtered = _allItems.Where(item =>
        {
            if (category is not null && !category.Matches(item)) return false;
            if (query.Length == 0) return true;
            return item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ItemId.Contains(query, StringComparison.OrdinalIgnoreCase);
        });
        IOrderedEnumerable<DesktopInventoryItem> ordered = SortKey switch
        {
            InventorySortKey.Count => SortDescending ? filtered.OrderByDescending(i => i.Quantity) : filtered.OrderBy(i => i.Quantity),
            InventorySortKey.Type => SortDescending
                ? filtered.OrderByDescending(i => i.KindLabel ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(i => i.KindLabel ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            InventorySortKey.AdventuresPerOrgan => SortDescending
                ? filtered.OrderBy(i => IsOrganConsumable(i) ? 0 : 1)
                    .ThenBy(i => i.AdventuresPerOrgan is null ? 1 : 0)
                    .ThenByDescending(i => i.AdventuresPerOrgan ?? 0d)
                    .ThenByDescending(i => i.AverageAdventures ?? 0d)
                : filtered.OrderBy(i => IsOrganConsumable(i) ? 0 : 1)
                    .ThenBy(i => i.AdventuresPerOrgan is null ? 1 : 0)
                    .ThenBy(i => i.AdventuresPerOrgan ?? 0d)
                    .ThenBy(i => i.AverageAdventures ?? 0d),
            _ => SortDescending ? filtered.OrderByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        };
        var rows = (SortKey == InventorySortKey.Name ? ordered : ordered.ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            .ThenBy(i => int.TryParse(i.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : int.MaxValue)
            .ThenBy(i => i.ItemId, StringComparer.Ordinal)
            .ToArray();

        var selectedId = SelectedItem?.ItemId;
        Items.Clear();
        foreach (var item in rows) Items.Add(item);
        // A refresh or filter change rebuilds the rows; keep the same item selected (with its new
        // quantity) so the detail pane and its buttons never describe a stale row.
        SelectedItem = selectedId is null ? null : Items.FirstOrDefault(row => row.ItemId == selectedId);
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(TotalCount));
    }

    private static IReadOnlyList<DesktopInventoryCategory> BuildCategories(InventoryViewModel owner)
    {
        DesktopInventoryCategory Make(string id, string label, ItemCategory? category) => new()
        {
            Id = id,
            Label = label,
            Matches = category is null ? _ => true : item => owner.Classify(item).Matches(category.Value)
        };

        return new[]
        {
            Make(InventoryFilterCategory.AllId, "All", null),
            Make(InventoryFilterCategory.ConsumableId, "Consumables", ItemCategory.Consumable),
            Make(InventoryFilterCategory.EquipmentId, "Equipment", ItemCategory.Gear),
            Make(InventoryFilterCategory.QuestId, "Quest", ItemCategory.Quest),
            Make(InventoryFilterCategory.UncategorizedId, "Misc", ItemCategory.Other)
        };
    }
}

public enum InventorySortKey { Name, Type, AdventuresPerOrgan, Count }

/// <summary>Stable ids for the inventory categories.</summary>
public static class InventoryFilterCategory
{
    public const string AllId = "all";
    public const string ConsumableId = "consumable";
    public const string GadgetId = "gadget";
    public const string TransferableId = "transferable";
    public const string DiscardableId = "discardable";
    public const string UncategorizedId = "uncategorized";
    public const string EquipmentId = "equipment";
    public const string QuestId = "quest";
}

/// <summary>The detail pane content for the selected inventory row.</summary>
public sealed record DesktopItemDetail
{
    public required string ItemId { get; init; }
    public required string Name { get; init; }
    public required int Quantity { get; init; }
    public string? ImageUrl { get; init; }
    public required IReadOnlyList<string> Uses { get; init; }
    public long? CheapestMallPrice { get; init; }
    public string? OrganUnit { get; init; }
    public string OrganShortUnit { get; init; } = "organ";
    public int OrganSize { get; init; }
    public int? LevelRequired { get; init; }
    public string? Quality { get; init; }
    public int? AdventuresMin { get; init; }
    public int? AdventuresMax { get; init; }
    public string? ConsumableHint { get; init; }

    public bool IsConsumableOrgan => OrganSize > 0 || !string.IsNullOrEmpty(OrganUnit);
    public double? AverageAdventures => AdventuresMin is { } min && AdventuresMax is { } max ? (min + max) / 2.0 : null;
    public double? AdventuresPerOrgan => OrganSize > 0 && AverageAdventures is { } avg ? avg / OrganSize : null;
    public string SizeText => OrganSize > 0 ? $"{OrganSize} {OrganUnit ?? "organ"}" : "—";
    public string QualityText => string.IsNullOrWhiteSpace(Quality) ? "—" : Quality;
    public string LevelText => LevelRequired is { } lvl && lvl > 0 ? $"Level {lvl}" : "None";
    public string AdventuresText => AdventuresMin is { } min && AdventuresMax is { } max
        ? (min == max
            ? min.ToString(CultureInfo.InvariantCulture)
            : $"{min}–{max} (avg {AverageAdventures!.Value.ToString("0.#", CultureInfo.InvariantCulture)})")
        : "—";
    public string AdventuresPerOrganText => AdventuresPerOrgan is { } apo
        ? $"{apo.ToString("0.0", CultureInfo.InvariantCulture)} adv/{OrganShortUnit}"
        : "—";

    public string UsesText => Uses.Count == 0 ? "—" : string.Join(", ", Uses);
    public string MallPriceText => CheapestMallPrice is { } price
        ? $"{price:N0} Meat"
        : "not looked up (use Mallsearch)";
}
