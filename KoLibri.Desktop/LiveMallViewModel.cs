using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace KoLibri.Desktop;

/// <summary>Filter mode for the own-shop store manager.</summary>
public enum OwnShopFilter
{
    All = 0,
    Changed = 1,
    Suggestions = 2,
    Hoarding = 3,
    Limited = 4
}

/// <summary>One validated pending price/limit change in the own store.</summary>
public sealed record ShopPendingChange(
    int ItemId,
    string ItemName,
    int Quantity,
    long CurrentPrice,
    long NewPrice,
    int CurrentLimit,
    int NewLimit)
{
    public bool IsHoarding => CurrentPrice >= ShopRepricer.HoardingPriceThreshold;
    public bool IsLoweringHoarding => IsHoarding && NewPrice < CurrentPrice;
    public bool PriceChanged => NewPrice != CurrentPrice;
    public bool LimitChanged => NewLimit != CurrentLimit;

    public string PriceChangeText => PriceChanged
        ? string.Create(CultureInfo.InvariantCulture, $"{CurrentPrice:N0} -> {NewPrice:N0} Meat")
        : string.Create(CultureInfo.InvariantCulture, $"{CurrentPrice:N0} Meat (unchanged)");

    public string LimitChangeText => LimitChanged
        ? $"{FormatLimit(CurrentLimit)} -> {FormatLimit(NewLimit)}"
        : $"{FormatLimit(CurrentLimit)} (unchanged)";

    private static string FormatLimit(int limit) => limit > 0 ? $"{limit}/day" : "unlimited";
}

/// <summary>One own-store listing with editable price/limit drafts, hoarding protection and optional reprice hints.</summary>
public sealed class MallStoreRow : INotifyPropertyChanged
{
    public const long MinMallPrice = 100L;
    public const long MaxMallPrice = 999_999_999L;
    public const int MaxDailyLimit = 100_000;

    private string? _draftPriceText;
    private string? _draftLimitText;
    private long? _competitorFloor;
    private long? _pricegunMedian;
    private long? _suggestedPrice;
    private string? _suggestionText;
    private bool _canTakeBack = true;

    public required string ItemId { get; init; }
    public required string ItemName { get; init; }
    public required long Price { get; init; }
    public required int Quantity { get; init; }
    public required int? PurchaseLimit { get; init; }
    public required string PriceText { get; init; }
    public required string QuantityText { get; init; }
    public required string LimitText { get; init; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int CurrentLimitPerDay => PurchaseLimit is > 0 ? PurchaseLimit.Value : 0;

    public bool IsHoarding => Price >= ShopRepricer.HoardingPriceThreshold;

    public bool IsLimited => CurrentLimitPerDay > 0;

    public string MetaText => string.Create(CultureInfo.InvariantCulture,
        $"#{ItemId} · {QuantityText} · current {PriceText} · limit {LimitText}");

    public string AccessiblePriceName => $"New price for {ItemName}";
    public string AccessibleLimitName => $"Daily limit for {ItemName}";
    public string AccessibleTakeBackName => $"Take back {ItemName}";

    public bool CanTakeBack
    {
        get => _canTakeBack;
        internal set
        {
            if (_canTakeBack == value) return;
            _canTakeBack = value;
            Raise();
        }
    }

    public string DraftPriceText
    {
        get => _draftPriceText ?? Price.ToString(CultureInfo.InvariantCulture);
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(_draftPriceText, normalized, StringComparison.Ordinal)) return;
            _draftPriceText = normalized;
            NotifyDraftChanged();
        }
    }

    public string DraftLimitText
    {
        get => _draftLimitText ?? (CurrentLimitPerDay > 0 ? CurrentLimitPerDay.ToString(CultureInfo.InvariantCulture) : "0");
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(_draftLimitText, normalized, StringComparison.Ordinal)) return;
            _draftLimitText = normalized;
            NotifyDraftChanged();
        }
    }

    public long? ParsedDraftPrice => TryParsePrice(DraftPriceText, out var parsed) ? parsed : null;

    public int? ParsedDraftLimit => TryParseLimit(DraftLimitText, out var parsed) ? parsed : null;

    public bool HasInvalidDraft => ParsedDraftPrice is null || ParsedDraftLimit is null;

    public bool HasPriceChange => ParsedDraftPrice is { } p && p != Price;

    public bool HasLimitChange => ParsedDraftLimit is { } l && l != CurrentLimitPerDay;

    public bool HasValidChange => !HasInvalidDraft && (HasPriceChange || HasLimitChange);

    public bool IsLoweringHoarding => IsHoarding && ParsedDraftPrice is { } p && p < Price;

    public bool ShowEditedBadge => HasValidChange && !IsLoweringHoarding;

    public string? ValidationError
    {
        get
        {
            if (ParsedDraftPrice is null)
                return "Price must be a whole number between 100 and 999,999,999 Meat.";
            if (ParsedDraftLimit is null)
                return "Daily limit must be 0 (or empty) for unlimited, or a positive whole number.";
            return null;
        }
    }

    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

    public long? CompetitorFloor
    {
        get => _competitorFloor;
        set
        {
            if (_competitorFloor == value) return;
            _competitorFloor = value;
            NotifyMarketChanged();
        }
    }

    public long? PricegunMedian
    {
        get => _pricegunMedian;
        set
        {
            if (_pricegunMedian == value) return;
            _pricegunMedian = value;
            NotifyMarketChanged();
        }
    }

    public long? SuggestedPrice
    {
        get => _suggestedPrice;
        set
        {
            var effective = IsHoarding ? null : value;
            if (_suggestedPrice == effective) return;
            _suggestedPrice = effective;
            NotifyMarketChanged();
        }
    }

    public string? SuggestionText
    {
        get => _suggestionText;
        set
        {
            if (string.Equals(_suggestionText, value, StringComparison.Ordinal)) return;
            _suggestionText = value;
            NotifyMarketChanged();
        }
    }

    public bool HasSuggestion => !IsHoarding && SuggestedPrice is { } s && s != Price;

    public bool HasMarketInfo => CompetitorFloor is not null || PricegunMedian is not null || !string.IsNullOrWhiteSpace(SuggestionText);

    public string MarketInfoText
    {
        get
        {
            var parts = new List<string>(4);
            if (CompetitorFloor is { } floor)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"Floor {floor:N0}"));
            if (PricegunMedian is { } median)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"Median {median:N0}"));
            if (HasSuggestion && SuggestedPrice is { } suggested)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"Suggest {suggested:N0}"));
            else if (!string.IsNullOrWhiteSpace(SuggestionText))
                parts.Add(SuggestionText!);
            return string.Join(" · ", parts);
        }
    }

    public void ResetDraft()
    {
        _draftPriceText = Price.ToString(CultureInfo.InvariantCulture);
        _draftLimitText = CurrentLimitPerDay > 0 ? CurrentLimitPerDay.ToString(CultureInfo.InvariantCulture) : "0";
        NotifyDraftChanged();
    }

    public void ApplySuggestion(RepriceSuggestion suggestion)
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        _competitorFloor = suggestion.CompetitorFloor;
        _pricegunMedian = suggestion.PricegunMedian;
        _suggestedPrice = IsHoarding ? null : suggestion.SuggestedPrice;
        _suggestionText = suggestion.Advice;
        NotifyMarketChanged();
    }

    public static bool TryParsePrice(string? text, out long price)
    {
        price = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var cleaned = text.Trim().Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        return long.TryParse(cleaned, NumberStyles.None, CultureInfo.InvariantCulture, out price)
            && price >= MinMallPrice && price <= MaxMallPrice;
    }

    public static bool TryParseLimit(string? text, out int limit)
    {
        limit = 0;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var cleaned = text.Trim().Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        return int.TryParse(cleaned, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
            && limit >= 0 && limit <= MaxDailyLimit;
    }

    private void NotifyDraftChanged()
    {
        Raise(nameof(DraftPriceText));
        Raise(nameof(DraftLimitText));
        Raise(nameof(ParsedDraftPrice));
        Raise(nameof(ParsedDraftLimit));
        Raise(nameof(HasInvalidDraft));
        Raise(nameof(HasPriceChange));
        Raise(nameof(HasLimitChange));
        Raise(nameof(HasValidChange));
        Raise(nameof(IsLoweringHoarding));
        Raise(nameof(ShowEditedBadge));
        Raise(nameof(ValidationError));
        Raise(nameof(HasValidationError));
    }

    private void NotifyMarketChanged()
    {
        Raise(nameof(CompetitorFloor));
        Raise(nameof(PricegunMedian));
        Raise(nameof(SuggestedPrice));
        Raise(nameof(SuggestionText));
        Raise(nameof(HasSuggestion));
        Raise(nameof(HasMarketInfo));
        Raise(nameof(MarketInfoText));
    }

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Store manager view model for the selected account's own mall listings:
/// live search &amp; filter, inline batch price/limit edits, undercut/Pricegun checks,
/// hard hoarding protection (&gt;= 100,000,000 Meat), take-back and add-from-inventory.
/// </summary>
public sealed class LiveMallViewModel : DesktopViewModel
{
    private readonly DesktopLiveDataProvider _provider;
    private readonly AccountRole _role;
    private readonly SessionLogViewModel? _log;
    private readonly KoLmafiaCatalog? _catalog;
    private string _searchText = string.Empty;
    private OwnShopFilter _filter = OwnShopFilter.All;
    private bool _isActionBusy;
    private bool _isCheckingPrices;
    private string _statusNote = string.Empty;
    private string? _actionError;
    private CancellationTokenSource? _checkPricesCts;

    public LiveMallViewModel(
        AccountRole role,
        DesktopLiveDataProvider provider,
        SessionLogViewModel? log = null,
        KoLmafiaCatalog? catalog = null)
    {
        _role = role;
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _log = log;
        _catalog = catalog;
    }

    public AccountRole Role => _role;

    /// <summary>All listings loaded from KoL for the selected role.</summary>
    public ObservableCollection<MallStoreRow> Rows { get; } = new();

    /// <summary>Listings matching the active search text and filter.</summary>
    public ObservableCollection<MallStoreRow> VisibleRows { get; } = new();

    public string[] FilterChoices { get; } =
    [
        "All",
        "Changed",
        "Suggestions",
        "Hoarding (>= 100M)",
        "Limited"
    ];

    public string SearchText
    {
        get => _searchText;
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(_searchText, normalized, StringComparison.Ordinal)) return;
            _searchText = normalized;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public OwnShopFilter Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedFilterIndex));
            ApplyFilter();
        }
    }

    public int SelectedFilterIndex
    {
        get => (int)_filter;
        set
        {
            var clamped = Math.Clamp(value, 0, FilterChoices.Length - 1);
            Filter = (OwnShopFilter)clamped;
        }
    }

    public string Summary { get; private set; } = "—";

    public int ListingCount => Rows.Count;
    public int TotalCount => Rows.Count;
    public int VisibleCount => VisibleRows.Count;
    public int ChangedCount => Rows.Count(r => r.HasValidChange);
    public int HoardingCount => Rows.Count(r => r.IsHoarding);
    public int SuggestionCount => Rows.Count(r => r.HasSuggestion);
    public bool HasInvalidDrafts => Rows.Any(r => r.HasInvalidDraft);
    public bool HasChanges => Rows.Any(r => r.HasValidChange || r.HasInvalidDraft);
    public bool IsOwnShopBusy => IsBusy || IsActionBusy || IsCheckingPrices;
    public bool CanInteract => !IsOwnShopBusy;
    public bool CanResetEdits => !IsOwnShopBusy && HasChanges;
    public bool CanSaveChanges => !IsOwnShopBusy && ChangedCount > 0 && !HasInvalidDrafts;
    public bool CanApplySuggestions => !IsOwnShopBusy && Rows.Any(r => !r.IsHoarding && r.SuggestedPrice is { } s && s != r.Price);
    public bool CanCheckPrices => !IsOwnShopBusy && VisibleRows.Count > 0;

    public bool IsActionBusy
    {
        get => _isActionBusy;
        private set
        {
            if (_isActionBusy == value) return;
            _isActionBusy = value;
            OnPropertyChanged();
            NotifyActionState();
        }
    }

    public bool IsCheckingPrices
    {
        get => _isCheckingPrices;
        private set
        {
            if (_isCheckingPrices == value) return;
            _isCheckingPrices = value;
            OnPropertyChanged();
            NotifyActionState();
        }
    }

    public string StatusNote
    {
        get => _statusNote;
        private set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(_statusNote, normalized, StringComparison.Ordinal)) return;
            _statusNote = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasStatusNote));
        }
    }

    public bool HasStatusNote => !string.IsNullOrWhiteSpace(_statusNote);

    public string? ActionError
    {
        get => _actionError;
        private set
        {
            if (string.Equals(_actionError, value, StringComparison.Ordinal)) return;
            _actionError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActionError));
        }
    }

    public bool HasActionError => !string.IsNullOrWhiteSpace(_actionError);

    public string FilterSummary
    {
        get
        {
            if (TotalCount == 0) return "0 / 0 listings";
            var parts = new List<string>(3)
            {
                string.Create(CultureInfo.InvariantCulture, $"Showing {VisibleCount:N0} / {TotalCount:N0}")
            };
            if (ChangedCount > 0)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{ChangedCount:N0} changed"));
            if (HoardingCount > 0)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{HoardingCount:N0} hoarding (>= 100M)"));
            if (HasInvalidDrafts)
                parts.Add("fix invalid edits");
            return string.Join(" · ", parts);
        }
    }

    public long TotalOffered => Rows.Sum(r => r.Price * r.Quantity);

    /// <summary>Loads the selected account’s store.</summary>
    public async Task LoadAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default,
        bool preserveNotice = false)
    {
        LoadState = DesktopLoadState.Loading;
        NotifyActionState();
        if (!preserveNotice)
            ActionError = null;
        try
        {
            var listings = await _provider.LoadOwnShopAsync(_role, cancellationToken, forceRefresh);
            ClearRows();
            if (listings is null)
            {
                Summary = $"Sign in as {_role} under Accounts to see store listings.";
                LoadState = DesktopLoadState.Empty;
                ApplyFilter();
                return;
            }

            foreach (var listing in listings)
                AddRow(CreateRow(listing));

            Summary = Rows.Count == 0
                ? "No own listings."
                : $"{Rows.Count} listings · {TotalOffered:N0} Meat offered";
            LoadState = Rows.Count == 0 ? DesktopLoadState.Empty : DesktopLoadState.Ready;
            ApplyFilter();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LoadState = DesktopLoadState.Empty;
            throw;
        }
        catch (Exception exception)
        {
            Summary = $"Store unavailable: {exception.Message}";
            ErrorMessage = exception.Message;
            LoadState = DesktopLoadState.Error;
        }
        finally
        {
            NotifyTotals();
        }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
        => IsOwnShopBusy ? Task.CompletedTask : LoadAsync(forceRefresh: true, cancellationToken);

    internal void ReportActionError(string message)
    {
        ActionError = message;
        _log?.Error(message);
    }

    /// <summary>Seeds rows offline (used by UiQa and tests without touching KoL).</summary>
    public void SeedRowsForQa(IEnumerable<MallStoreRow> rows, string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ClearRows();
        foreach (var row in rows) AddRow(row);
        Summary = summary ?? (Rows.Count == 0
            ? "No own listings."
            : $"{Rows.Count} listings · {TotalOffered:N0} Meat offered");
        LoadState = Rows.Count == 0 ? DesktopLoadState.Empty : DesktopLoadState.Ready;
        ActionError = null;
        ApplyFilter();
        NotifyTotals();
    }

    /// <summary>Discards all unsaved price and daily-limit edits.</summary>
    public void ResetEdits()
    {
        foreach (var row in Rows) row.ResetDraft();
        ActionError = null;
        StatusNote = "Edits reset.";
        ApplyFilter();
        NotifyTotals();
    }

    /// <summary>Returns all valid pending price/limit changes across the store.</summary>
    public IReadOnlyList<ShopPendingChange> GetPendingChanges()
    {
        var changes = new List<ShopPendingChange>();
        foreach (var row in Rows)
        {
            if (!row.HasValidChange) continue;
            if (!int.TryParse(row.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                continue;
            changes.Add(new ShopPendingChange(
                id,
                row.ItemName,
                row.Quantity,
                row.Price,
                row.ParsedDraftPrice!.Value,
                row.CurrentLimitPerDay,
                row.ParsedDraftLimit!.Value));
        }
        return changes;
    }

    /// <summary>True when at least one change lowers an item priced at &gt;= 100,000,000 Meat.</summary>
    public static bool RequiresHoardingUnlock(IReadOnlyList<ShopPendingChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return changes.Any(c => c.IsLoweringHoarding);
    }

    /// <summary>
    /// Sequentially queries Mall offers and Pricegun history for the currently visible listings,
    /// excludes all own accounts (Main &amp; Mallbot by ID and player name), and computes <see cref="ShopRepricer"/> suggestions.
    /// </summary>
    public async Task CheckPricesAsync(CancellationToken cancellationToken = default)
    {
        if (IsOwnShopBusy) return;
        var targets = VisibleRows.ToArray();
        if (targets.Length == 0) return;

        _checkPricesCts?.Cancel();
        _checkPricesCts?.Dispose();
        _checkPricesCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _checkPricesCts.Token;

        IsActionBusy = true;
        IsCheckingPrices = true;
        ActionError = null;
        var checkedCount = 0;
        try
        {
            var (ownIds, ownNames) = await _provider.GetOwnStoreIdentityAsync(_role, ct);
            var options = new ShopRepricerOptions { OwnStoreNames = ownNames };

            foreach (var row in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (!int.TryParse(row.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
                    continue;
                StatusNote = $"Checking prices {checkedCount + 1} / {targets.Length}: {row.ItemName}...";
                var offers = await _provider.LoadOffersAsync(_role, itemId, forceRefresh: true, ct);
                var history = await _provider.LoadPriceHistoryAsync(itemId, ct);
                var ownListing = new ShopListing(itemId, row.ItemName, row.Quantity, row.Price, row.CurrentLimitPerDay);
                var suggestion = ShopRepricer.Suggest(ownListing, offers, ownIds, history, options);
                row.ApplySuggestion(suggestion);
                checkedCount++;
            }

            var suggestable = targets.Count(r => r.HasSuggestion);
            var protectedCount = targets.Count(r => r.IsHoarding);
            var suffix = protectedCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $", {protectedCount:N0} hoarding protected.")
                : ".";
            StatusNote = string.Create(CultureInfo.InvariantCulture,
                $"Checked {checkedCount:N0} listing(s): {suggestable:N0} suggestion(s){suffix}");
            _log?.Search($"Own shop price check ({_role}): {checkedCount} checked, {suggestable} suggestion(s).");
        }
        catch (OperationCanceledException)
        {
            StatusNote = $"Price check cancelled after {checkedCount} listing(s).";
        }
        catch (Exception ex)
        {
            ActionError = $"Price check failed: {ex.Message}";
            _log?.Error($"Own shop price check failed: {ex.Message}");
        }
        finally
        {
            IsCheckingPrices = false;
            IsActionBusy = false;
            ApplyFilter();
            NotifyTotals();
        }
    }

    public void CancelPriceCheck() => _checkPricesCts?.Cancel();

    /// <summary>
    /// Copies <see cref="MallStoreRow.SuggestedPrice"/> into <see cref="MallStoreRow.DraftPriceText"/>
    /// strictly for non-hoarding listings. Items priced at &gt;= 100,000,000 Meat are never lowered automatically.
    /// </summary>
    public int ApplySuggestions()
    {
        var applied = 0;
        var skippedHoarding = 0;
        foreach (var row in Rows)
        {
            if (row.IsHoarding)
            {
                skippedHoarding++;
                continue;
            }
            if (row.SuggestedPrice is { } suggested && suggested >= MallStoreRow.MinMallPrice && suggested != row.Price)
            {
                row.DraftPriceText = suggested.ToString(CultureInfo.InvariantCulture);
                applied++;
            }
        }
        var suffix = skippedHoarding > 0
            ? string.Create(CultureInfo.InvariantCulture, $" ({skippedHoarding:N0} hoarding item(s) protected).")
            : ".";
        StatusNote = applied == 0
            ? "No non-hoarding price suggestions to apply."
            : string.Create(CultureInfo.InvariantCulture,
                $"Applied {applied:N0} suggestion(s) to draft edits{suffix}");
        ApplyFilter();
        NotifyTotals();
        return applied;
    }

    /// <summary>
    /// Saves all pending price/limit edits through <see cref="Shop.RepriceAsync"/>.
    /// Refuses without sending any request if a hoarding item is being lowered without explicit unlock.
    /// </summary>
    public Task<ActionResult> SaveChangesAsync(bool hoardingUnlocked = false, CancellationToken cancellationToken = default)
    {
        ActionError = null;
        if (HasInvalidDrafts)
        {
            const string msg = "Fix invalid price or daily limit values before saving.";
            ActionError = msg;
            return Task.FromResult(new ActionResult(ActionStatus.Rejected, 0, msg, null));
        }
        return SaveChangesAsync(GetPendingChanges(), hoardingUnlocked, cancellationToken);
    }

    /// <summary>
    /// Saves the exact <paramref name="confirmedChanges"/> snapshot confirmed in the dialog through <see cref="Shop.RepriceAsync"/>.
    /// Refuses without sending any request if a hoarding item is being lowered without explicit unlock.
    /// </summary>
    public async Task<ActionResult> SaveChangesAsync(
        IReadOnlyList<ShopPendingChange> confirmedChanges,
        bool hoardingUnlocked = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmedChanges);
        ActionError = null;
        if (IsOwnShopBusy)
        {
            const string msg = "Another store operation is already running.";
            ActionError = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }
        var changes = confirmedChanges.ToArray();
        if (changes.Length == 0)
        {
            const string msg = "No shop changes to save.";
            StatusNote = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }
        if (changes.Any(c => c.ItemId <= 0 || c.CurrentPrice < 0
                || c.NewPrice < MallStoreRow.MinMallPrice || c.NewPrice > MallStoreRow.MaxMallPrice
                || c.NewLimit < 0)
            || changes.GroupBy(c => c.ItemId).Any(g => g.Count() > 1))
        {
            const string msg = "Price must be between 100 and 999,999,999 Meat, daily limit must not be negative, and each item may appear once.";
            ActionError = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }
        if (RequiresHoardingUnlock(changes) && !hoardingUnlocked)
        {
            const string msg = "Hoarding protection: explicit unlock is required before lowering item(s) priced at 100,000,000 Meat or more.";
            ActionError = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }

        IsActionBusy = true;
        try
        {
            var payload = changes.Select(c => new ShopPriceChange(
                c.ItemId,
                c.NewPrice,
                c.NewLimit == c.CurrentLimit ? null : c.NewLimit)
            {
                ExpectedPrice = c.CurrentPrice
            }).ToArray();

            var result = await _provider.RepriceOwnShopAsync(_role, payload, cancellationToken);
            if (result.Status == ActionStatus.Done)
            {
                var summary = $"Updated {changes.Length} own-shop listing(s): "
                    + string.Join(", ", changes.Take(3).Select(c => $"{c.ItemName} ({c.PriceChangeText})"))
                    + (changes.Length > 3 ? $" +{changes.Length - 3} more" : string.Empty);
                StatusNote = summary;
                _log?.Info(summary);
                await LoadAsync(forceRefresh: true, cancellationToken, preserveNotice: false);
            }
            else
            {
                var msg = result.Rejection ?? $"Shop update returned {result.Status}.";
                ActionError = msg;
                _log?.Error($"Own shop update failed ({result.Status}): {msg}");
                if (result.Status is ActionStatus.Partial or ActionStatus.Unclear)
                    await LoadAsync(forceRefresh: true, cancellationToken, preserveNotice: true);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ActionError = ex.Message;
            _log?.Error($"Own shop update failed: {ex.Message}");
            return new ActionResult(ActionStatus.Rejected, 0, ex.Message, null);
        }
        finally
        {
            IsActionBusy = false;
            NotifyTotals();
        }
    }

    /// <summary>Takes back <paramref name="quantity"/> of <paramref name="itemId"/> from the own store into inventory.</summary>
    public async Task<ActionResult> TakeBackAsync(int itemId, int quantity, CancellationToken cancellationToken = default)
    {
        ActionError = null;
        if (IsOwnShopBusy)
        {
            const string msg = "Another store operation is already running.";
            ActionError = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }
        if (itemId <= 0 || quantity <= 0)
        {
            const string msg = "Item ID and quantity must be positive.";
            ActionError = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }

        IsActionBusy = true;
        try
        {
            var itemName = Rows.FirstOrDefault(r => r.ItemId == itemId.ToString(CultureInfo.InvariantCulture))?.ItemName ?? $"item {itemId}";
            var result = await _provider.TakeBackFromOwnShopAsync(_role, itemId, quantity, cancellationToken);
            if (result.Status == ActionStatus.Done)
            {
                var msg = $"Took back {quantity:N0} × {itemName} from store.";
                StatusNote = msg;
                _log?.Info(msg);
                await LoadAsync(forceRefresh: true, cancellationToken, preserveNotice: false);
            }
            else
            {
                var msg = result.Rejection ?? $"Take back failed ({result.Status}).";
                ActionError = msg;
                _log?.Error($"Take back {quantity} × {itemName} failed: {msg}");
                if (result.Status == ActionStatus.Unclear)
                    await LoadAsync(forceRefresh: true, cancellationToken, preserveNotice: true);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ActionError = ex.Message;
            _log?.Error($"Take back item {itemId} failed: {ex.Message}");
            return new ActionResult(ActionStatus.Rejected, 0, ex.Message, null);
        }
        finally
        {
            IsActionBusy = false;
            NotifyTotals();
        }
    }

    /// <summary>Loads inventory for the Add-from-inventory dialog.</summary>
    public async Task<DesktopInventorySnapshot> LoadInventoryForAddAsync(bool forceRefresh = true, CancellationToken cancellationToken = default)
    {
        IsActionBusy = true;
        try
        {
            return await _provider.LoadInventoryAsync(_role, forceRefresh, _catalog, cancellationToken);
        }
        finally
        {
            IsActionBusy = false;
        }
    }

    /// <summary>Adds inventory items to the own store through <see cref="Shop.AddAsync"/>.</summary>
    public async Task<ActionResult> AddFromInventoryAsync(
        int itemId, int quantity, long price, int limitPerDay = 0, CancellationToken cancellationToken = default)
    {
        ActionError = null;
        if (IsOwnShopBusy)
        {
            const string msg = "Another store operation is already running.";
            ActionError = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }
        if (itemId <= 0 || quantity <= 0 || price < MallStoreRow.MinMallPrice || price > MallStoreRow.MaxMallPrice || limitPerDay < 0)
        {
            const string msg = "Invalid item, quantity, price (100–999,999,999) or daily limit.";
            ActionError = msg;
            return new ActionResult(ActionStatus.Rejected, 0, msg, null);
        }

        IsActionBusy = true;
        try
        {
            var result = await _provider.AddToOwnShopAsync(_role, itemId, quantity, price, limitPerDay, cancellationToken);
            if (result.Status == ActionStatus.Done)
            {
                var limitText = limitPerDay > 0 ? $", limit {limitPerDay}/day" : string.Empty;
                var msg = string.Create(CultureInfo.InvariantCulture,
                    $"Added {quantity:N0} × item #{itemId} to store at {price:N0} Meat{limitText}.");
                StatusNote = msg;
                _log?.Info(msg);
                await LoadAsync(forceRefresh: true, cancellationToken, preserveNotice: false);
            }
            else
            {
                var msg = result.Rejection ?? $"Adding to store failed ({result.Status}).";
                ActionError = msg;
                _log?.Error($"Add item #{itemId} to store failed: {msg}");
                if (result.Status == ActionStatus.Unclear)
                    await LoadAsync(forceRefresh: true, cancellationToken, preserveNotice: true);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ActionError = ex.Message;
            _log?.Error($"Add item #{itemId} to store failed: {ex.Message}");
            return new ActionResult(ActionStatus.Rejected, 0, ex.Message, null);
        }
        finally
        {
            IsActionBusy = false;
            NotifyTotals();
        }
    }

    private void ClearRows()
    {
        foreach (var row in Rows) row.PropertyChanged -= RowPropertyChanged;
        Rows.Clear();
    }

    private void AddRow(MallStoreRow row)
    {
        row.CanTakeBack = CanInteract;
        row.PropertyChanged += RowPropertyChanged;
        Rows.Add(row);
    }

    private void RowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MallStoreRow.HasValidChange)
            or nameof(MallStoreRow.HasInvalidDraft)
            or nameof(MallStoreRow.HasSuggestion)
            or nameof(MallStoreRow.IsLoweringHoarding))
        {
            if (_filter is OwnShopFilter.Changed or OwnShopFilter.Suggestions)
                ApplyFilter();
            NotifyTotals();
        }
    }

    private void ApplyFilter()
    {
        var term = _searchText.Trim();
        var matching = Rows.Where(row => MatchesSearch(row, term) && MatchesFilter(row, _filter)).ToArray();

        // Preserve existing order cleanly and avoid unnecessary resets when unchanged.
        if (matching.Length == VisibleRows.Count && matching.SequenceEqual(VisibleRows))
        {
            NotifyActionState();
            return;
        }

        VisibleRows.Clear();
        foreach (var row in matching) VisibleRows.Add(row);
        OnPropertyChanged(nameof(VisibleCount));
        OnPropertyChanged(nameof(FilterSummary));
        NotifyActionState();
    }

    private static bool MatchesSearch(MallStoreRow row, string term)
    {
        if (string.IsNullOrEmpty(term)) return true;
        return row.ItemName.Contains(term, StringComparison.OrdinalIgnoreCase)
            || string.Equals(row.ItemId, term, StringComparison.Ordinal);
    }

    private static bool MatchesFilter(MallStoreRow row, OwnShopFilter filter) => filter switch
    {
        OwnShopFilter.Changed => row.HasValidChange || row.HasInvalidDraft,
        OwnShopFilter.Suggestions => row.HasSuggestion,
        OwnShopFilter.Hoarding => row.IsHoarding,
        OwnShopFilter.Limited => row.IsLimited,
        _ => true
    };

    private static MallStoreRow CreateRow(ShopListing listing)
    {
        var id = listing.Item.Id.ToString(CultureInfo.InvariantCulture);
        int? limit = listing.LimitPerDay > 0 ? listing.LimitPerDay : null;
        return new MallStoreRow
        {
            ItemId = id,
            ItemName = string.IsNullOrWhiteSpace(listing.Name) ? id : listing.Name,
            Price = listing.Price,
            Quantity = listing.Quantity,
            PurchaseLimit = limit,
            PriceText = $"{listing.Price:N0} Meat",
            QuantityText = listing.Quantity == 1 ? "1 pc" : $"{listing.Quantity:N0} pcs",
            LimitText = limit is > 0 ? $"{limit} / day" : "—"
        };
    }

    private void NotifyTotals()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ListingCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(VisibleCount));
        OnPropertyChanged(nameof(ChangedCount));
        OnPropertyChanged(nameof(HoardingCount));
        OnPropertyChanged(nameof(SuggestionCount));
        OnPropertyChanged(nameof(HasInvalidDrafts));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(FilterSummary));
        OnPropertyChanged(nameof(TotalOffered));
        NotifyActionState();
    }

    private void NotifyActionState()
    {
        var canInteract = CanInteract;
        foreach (var row in Rows) row.CanTakeBack = canInteract;
        OnPropertyChanged(nameof(IsOwnShopBusy));
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(CanResetEdits));
        OnPropertyChanged(nameof(CanSaveChanges));
        OnPropertyChanged(nameof(CanApplySuggestions));
        OnPropertyChanged(nameof(CanCheckPrices));
    }
}

public sealed record MallMarketRow(string Store, string Price, string Stock, string Limit);
