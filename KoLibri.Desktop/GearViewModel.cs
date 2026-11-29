using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace KoLibri.Desktop;

public sealed record GearFamiliarOption(
    int FamiliarId,
    string Species,
    string CustomName,
    int Weight,
    int? EquippedItemId,
    string? EquippedItemName,
    bool IsActive)
{
    public string DisplayText
    {
        get
        {
            var baseText = $"{CustomName} · {Species} (#{FamiliarId.ToString(CultureInfo.InvariantCulture)}) · {Weight.ToString(CultureInfo.InvariantCulture)} lb";
            if (!string.IsNullOrWhiteSpace(EquippedItemName))
                baseText += $" · {EquippedItemName}";
            if (IsActive)
                baseText += " · active";
            return baseText;
        }
    }

    public override string ToString() => DisplayText;
}

public sealed record GearItemOption(int ItemId, string Name, int Quantity)
{
    public string DisplayText => $"{Name} (#{ItemId.ToString(CultureInfo.InvariantCulture)}) · x{Quantity.ToString(CultureInfo.InvariantCulture)}";
    public override string ToString() => DisplayText;
}

public sealed record GearOutfitOption(int OutfitId, string Name, bool IsCustom)
{
    public string DisplayText => $"{Name} · {(IsCustom ? "Custom" : "Standard")}";
    public override string ToString() => DisplayText;
}

public sealed record MaximizerGoalOption(ModifierGoal Goal, string Label)
{
    public override string ToString() => Label;
}

public sealed record MaximizerChangeRow(
    EquipSlot Slot,
    string SlotLabel,
    string TransitionText,
    string DeltaText,
    decimal Delta);

public sealed record MaximizerExecutionReport(
    int CompletedSteps,
    int TotalSteps,
    ActionStatus FinalStatus,
    string Summary,
    IReadOnlyList<(MaximizerStep Step, ActionResult Result)> StepResults);

/// <summary>Testable UI state for <see cref="GearView"/>: searchable familiar/outfit pickers and loadout maximizer.</summary>
public sealed class GearViewModel : INotifyPropertyChanged
{
    private IReadOnlyList<GearFamiliarOption> _allFamiliars = Array.Empty<GearFamiliarOption>();
    private IReadOnlyList<GearItemOption> _allFamiliarItems = Array.Empty<GearItemOption>();
    private IReadOnlyList<GearOutfitOption> _allOutfits = Array.Empty<GearOutfitOption>();

    private string _familiarSearchText = string.Empty;
    private string _familiarItemSearchText = string.Empty;
    private string _outfitSearchText = string.Empty;
    private GearFamiliarOption? _selectedFamiliar;
    private GearItemOption? _selectedFamiliarItem;
    private GearOutfitOption? _selectedOutfit;
    private MaximizerGoalOption _selectedGoal;
    private ModifierMaximizerResult? _lastMaximizerResult;
    private bool _hasPreviewFamiliarBaseline;
    private int? _previewFamiliarId;
    private string _maximizerSummary = string.Empty;

    public GearViewModel()
    {
        GoalChoices = ModifierMaximizer.AllGoals
            .Select(g => new MaximizerGoalOption(g, ModifierMaximizer.GoalDisplayName(g)))
            .ToArray();
        _selectedGoal = GoalChoices[0];
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<GearFamiliarOption> FilteredFamiliars { get; } = new();
    public ObservableCollection<GearItemOption> FilteredFamiliarItems { get; } = new();
    public ObservableCollection<GearOutfitOption> FilteredOutfits { get; } = new();
    public ObservableCollection<MaximizerChangeRow> MaximizerChanges { get; } = new();

    public IReadOnlyList<MaximizerGoalOption> GoalChoices { get; }

    public string FamiliarSearchText
    {
        get => _familiarSearchText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_familiarSearchText, next, StringComparison.Ordinal)) return;
            _familiarSearchText = next;
            OnPropertyChanged();
            RefreshFilteredFamiliars();
        }
    }

    public GearFamiliarOption? SelectedFamiliar
    {
        get => _selectedFamiliar;
        set => SetProperty(ref _selectedFamiliar, value);
    }

    public string FamiliarItemSearchText
    {
        get => _familiarItemSearchText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_familiarItemSearchText, next, StringComparison.Ordinal)) return;
            _familiarItemSearchText = next;
            OnPropertyChanged();
            RefreshFilteredFamiliarItems();
        }
    }

    public GearItemOption? SelectedFamiliarItem
    {
        get => _selectedFamiliarItem;
        set => SetProperty(ref _selectedFamiliarItem, value);
    }

    public string OutfitSearchText
    {
        get => _outfitSearchText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_outfitSearchText, next, StringComparison.Ordinal)) return;
            _outfitSearchText = next;
            OnPropertyChanged();
            RefreshFilteredOutfits();
        }
    }

    public GearOutfitOption? SelectedOutfit
    {
        get => _selectedOutfit;
        set => SetProperty(ref _selectedOutfit, value);
    }

    public MaximizerGoalOption SelectedGoal
    {
        get => _selectedGoal;
        set
        {
            if (value is null) return;
            if (SetProperty(ref _selectedGoal, value))
                InvalidateMaximizerPreview();
        }
    }

    public int? PreviewFamiliarId => _previewFamiliarId;

    public ModifierMaximizerResult? LastMaximizerResult
    {
        get => _lastMaximizerResult;
        private set
        {
            if (!SetProperty(ref _lastMaximizerResult, value)) return;
            OnPropertyChanged(nameof(CanEquipMaximized));
        }
    }

    public bool CanEquipMaximized => _lastMaximizerResult is { Changes.Count: > 0 };

    public string MaximizerSummary
    {
        get => _maximizerSummary;
        private set => SetProperty(ref _maximizerSummary, value);
    }

    public void InvalidateMaximizerPreview(string? reason = null)
    {
        _hasPreviewFamiliarBaseline = false;
        _previewFamiliarId = null;
        LastMaximizerResult = null;
        MaximizerChanges.Clear();
        MaximizerSummary = reason ?? string.Empty;
    }

    public bool MatchesPreviewBaseline(Status status, Equipment equipment)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(equipment);
        if (_lastMaximizerResult is not { } plan) return false;
        if (_hasPreviewFamiliarBaseline && NormalizeFamiliarId(status.FamiliarId) != NormalizeFamiliarId(_previewFamiliarId))
            return false;
        foreach (var (slot, expected) in plan.CurrentSlots)
        {
            var current = equipment.Slots.TryGetValue(slot, out var worn) ? worn : null;
            if (current != expected)
                return false;
        }
        return true;
    }

    public static bool TryResolveManualOrPickerId(
        string? manualText,
        int? pickerId,
        bool allowNegative,
        string targetKind,
        out int resolvedId,
        out string? error)
    {
        var trimmed = manualText?.Trim() ?? string.Empty;
        if (trimmed.Length > 0)
        {
            if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed == 0
                || (!allowNegative && parsed < 0))
            {
                resolvedId = 0;
                error = allowNegative
                    ? $"Invalid {targetKind} ID '{trimmed}'. Enter a non-zero numeric ID or clear the field to use the picker."
                    : $"Invalid {targetKind} ID '{trimmed}'. Enter a positive numeric ID or clear the field to use the picker.";
                return false;
            }
            resolvedId = parsed;
            error = null;
            return true;
        }

        if (pickerId is { } pid && (allowNegative ? pid != 0 : pid > 0))
        {
            resolvedId = pid;
            error = null;
            return true;
        }

        resolvedId = 0;
        error = $"Select a {targetKind} or enter a {targetKind} ID.";
        return false;
    }

    private static int NormalizeFamiliarId(int? familiarId) => familiarId is > 0 ? familiarId.Value : 0;

    public void SetFamiliars(IReadOnlyList<OwnedFamiliar> familiars)
    {
        ArgumentNullException.ThrowIfNull(familiars);
        _allFamiliars = familiars
            .Select(f => new GearFamiliarOption(
                f.FamiliarId, f.Species, f.CustomName, f.Weight, f.EquippedItemId, f.EquippedItemName, f.IsActive))
            .ToArray();
        if (_lastMaximizerResult is not null && _hasPreviewFamiliarBaseline)
        {
            var activeId = familiars.FirstOrDefault(f => f.IsActive)?.FamiliarId;
            if (NormalizeFamiliarId(activeId) != NormalizeFamiliarId(_previewFamiliarId))
                InvalidateMaximizerPreview("Active familiar changed — run Maximize preview again.");
        }
        RefreshFilteredFamiliars();
    }

    public void SetFamiliarItems(Inventory inventory, KoLmafiaCatalog? catalog)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        var familiarIds = catalog is null
            ? null
            : catalog.Items
                .Where(i => i.PrimaryUse.Any(u => string.Equals(u, "familiar", StringComparison.OrdinalIgnoreCase)))
                .Select(i => i.Id)
                .ToHashSet(StringComparer.Ordinal);

        _allFamiliarItems = inventory.Items
            .Where(i => i.Quantity > 0 && (familiarIds is null || familiarIds.Contains(i.Item.Id.ToString(CultureInfo.InvariantCulture))))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Item.Id)
            .Select(i => new GearItemOption(i.Item.Id, i.Name, i.Quantity))
            .ToArray();
        RefreshFilteredFamiliarItems();
    }

    public void SetOutfits(IReadOnlyList<AvailableOutfit> outfits)
    {
        ArgumentNullException.ThrowIfNull(outfits);
        _allOutfits = outfits
            .Select(o => new GearOutfitOption(o.OutfitId, o.Name, o.IsCustom))
            .ToArray();
        RefreshFilteredOutfits();
    }

    public ModifierMaximizerResult PreviewMaximize(
        KoLmafiaCatalog catalog,
        Status status,
        Equipment equipment,
        Inventory inventory,
        ModifierGoal? goal = null)
    {
        var chosenGoal = goal ?? SelectedGoal.Goal;
        var result = ModifierMaximizer.Maximize(catalog, status, equipment, inventory, chosenGoal);
        ApplyMaximizerPreview(result, status.FamiliarId);
        return result;
    }

    public void ApplyMaximizerPreview(ModifierMaximizerResult result, int? activeFamiliarId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        _hasPreviewFamiliarBaseline = true;
        _previewFamiliarId = activeFamiliarId;
        LastMaximizerResult = result;
        MaximizerChanges.Clear();
        foreach (var change in result.Changes)
        {
            var cur = change.CurrentItemName ?? "(empty)";
            var prop = change.ProposedItemName ?? "(unequip)";
            var deltaText = change.Delta.ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture);
            MaximizerChanges.Add(new MaximizerChangeRow(
                change.Slot,
                SlotLabel(change.Slot),
                $"{cur} → {prop}",
                deltaText,
                change.Delta));
        }

        if (result.Changes.Count == 0)
        {
            MaximizerSummary = $"Already optimal for {result.GoalLabel} (score {result.CurrentScore.ToString("0.##", CultureInfo.InvariantCulture)}).";
        }
        else
        {
            var curStr = result.CurrentScore.ToString("0.##", CultureInfo.InvariantCulture);
            var propStr = result.ProposedScore.ToString("0.##", CultureInfo.InvariantCulture);
            var deltaStr = result.TotalDelta.ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture);
            MaximizerSummary = $"{result.GoalLabel}: {curStr} → {propStr} ({deltaStr}) · {result.Changes.Count.ToString(CultureInfo.InvariantCulture)} slot change(s)";
        }
    }

    public async Task<MaximizerExecutionReport> ExecuteMaximizedLoadoutAsync(
        Func<MaximizerStep, CancellationToken, Task<ActionResult>> executeStep,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executeStep);
        var plan = LastMaximizerResult;
        if (plan is null || plan.OrderedSteps.Count == 0)
            return new MaximizerExecutionReport(0, 0, ActionStatus.Done, "Nothing to equip.", Array.Empty<(MaximizerStep, ActionResult)>());

        var results = new List<(MaximizerStep Step, ActionResult Result)>(plan.OrderedSteps.Count);
        var completed = 0;

        foreach (var step in plan.OrderedSteps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var verb = step.Kind == MaximizerStepKind.Unequip
                ? $"unequip {SlotLabel(step.Slot)}"
                : $"equip {step.ItemName ?? step.Item?.Id.ToString(CultureInfo.InvariantCulture)}";

            ActionResult outcome;
            try
            {
                outcome = await executeStep(step, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var failedResult = new ActionResult(ActionStatus.Unclear, 0, $"{ex.GetType().Name}: {ex.Message}", null);
                results.Add((step, failedResult));
                var summary = $"Stopped after {completed}/{plan.OrderedSteps.Count} step(s) on {verb} ({ex.GetType().Name}): {ex.Message}";
                InvalidateMaximizerPreview(summary);
                return new MaximizerExecutionReport(completed, plan.OrderedSteps.Count, ActionStatus.Unclear, summary, results);
            }

            results.Add((step, outcome));
            if (outcome.Status != ActionStatus.Done)
            {
                var detail = outcome.Rejection ?? outcome.Status.ToString();
                var summary = $"Stopped after {completed}/{plan.OrderedSteps.Count} step(s) on {verb} ({outcome.Status}): {detail}";
                InvalidateMaximizerPreview(summary);
                return new MaximizerExecutionReport(completed, plan.OrderedSteps.Count, outcome.Status, summary, results);
            }
            completed++;
        }

        return new MaximizerExecutionReport(
            completed,
            plan.OrderedSteps.Count,
            ActionStatus.Done,
            $"Equipped maximized {plan.GoalLabel} loadout ({completed} step(s), {plan.TotalDelta.ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture)}).",
            results);
    }

    public void Clear()
    {
        _allFamiliars = Array.Empty<GearFamiliarOption>();
        _allFamiliarItems = Array.Empty<GearItemOption>();
        _allOutfits = Array.Empty<GearOutfitOption>();
        FilteredFamiliars.Clear();
        FilteredFamiliarItems.Clear();
        FilteredOutfits.Clear();
        MaximizerChanges.Clear();
        SelectedFamiliar = null;
        SelectedFamiliarItem = null;
        SelectedOutfit = null;
        InvalidateMaximizerPreview();
    }

    private void RefreshFilteredFamiliars()
    {
        var query = _familiarSearchText.Trim();
        var prevId = _selectedFamiliar?.FamiliarId;
        FilteredFamiliars.Clear();
        foreach (var fam in _allFamiliars)
        {
            if (query.Length == 0
                || fam.CustomName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || fam.Species.Contains(query, StringComparison.OrdinalIgnoreCase)
                || fam.FamiliarId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (fam.EquippedItemName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                FilteredFamiliars.Add(fam);
            }
        }
        SelectedFamiliar = (prevId is { } id ? FilteredFamiliars.FirstOrDefault(f => f.FamiliarId == id) : null)
            ?? FilteredFamiliars.FirstOrDefault(f => f.IsActive)
            ?? FilteredFamiliars.FirstOrDefault();
    }

    private void RefreshFilteredFamiliarItems()
    {
        var query = _familiarItemSearchText.Trim();
        var prevId = _selectedFamiliarItem?.ItemId;
        FilteredFamiliarItems.Clear();
        foreach (var item in _allFamiliarItems)
        {
            if (query.Length == 0
                || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ItemId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredFamiliarItems.Add(item);
            }
        }
        SelectedFamiliarItem = (prevId is { } id ? FilteredFamiliarItems.FirstOrDefault(i => i.ItemId == id) : null)
            ?? FilteredFamiliarItems.FirstOrDefault();
    }

    private void RefreshFilteredOutfits()
    {
        var query = _outfitSearchText.Trim();
        var prevId = _selectedOutfit?.OutfitId;
        FilteredOutfits.Clear();
        foreach (var outfit in _allOutfits)
        {
            var kind = outfit.IsCustom ? "custom" : "standard";
            if (query.Length == 0
                || outfit.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || outfit.OutfitId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase)
                || kind.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredOutfits.Add(outfit);
            }
        }
        SelectedOutfit = (prevId is { } id ? FilteredOutfits.FirstOrDefault(o => o.OutfitId == id) : null)
            ?? FilteredOutfits.FirstOrDefault();
    }

    internal static string SlotLabel(EquipSlot slot) => slot switch
    {
        EquipSlot.Hat => "Hat",
        EquipSlot.Back => "Back",
        EquipSlot.Shirt => "Shirt",
        EquipSlot.Weapon => "Weapon",
        EquipSlot.OffHand => "Off-hand",
        EquipSlot.Pants => "Pants",
        EquipSlot.Accessory1 => "Accessory 1",
        EquipSlot.Accessory2 => "Accessory 2",
        EquipSlot.Accessory3 => "Accessory 3",
        EquipSlot.Familiar => "Familiar",
        _ => slot.ToString()
    };

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
