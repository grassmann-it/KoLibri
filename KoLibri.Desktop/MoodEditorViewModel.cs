using System.Collections.ObjectModel;
using System.Globalization;

namespace KoLibri.Desktop;

/// <summary>One editable mood effect row in the Adventures tab's Mood expander.</summary>
public sealed class MoodRowViewModel : DesktopViewModel
{
    private string _effectText = string.Empty;
    private string _minTurnsText = "5";
    private string _stepText = string.Empty;
    private string _previewStatus = string.Empty;
    private int? _loadedEffectId;
    private string? _loadedEffectName;
    private string? _loadedDisplayText;

    public MoodRowViewModel() { }

    public MoodRowViewModel(string effectText, int minTurns, string stepText, string previewStatus = "")
    {
        _effectText = effectText ?? string.Empty;
        _minTurnsText = Math.Max(1, minTurns).ToString(CultureInfo.InvariantCulture);
        _stepText = stepText ?? string.Empty;
        _previewStatus = previewStatus ?? string.Empty;
    }

    internal static MoodRowViewModel FromEntry(MoodEntry entry, KoLmafiaCatalog? catalog, GameData? data)
    {
        var displayEffect = MoodParser.FormatEffect(entry, catalog);
        return new MoodRowViewModel(
            displayEffect,
            entry.MinTurns,
            MoodParser.FormatStep(entry, catalog, data))
        {
            _loadedEffectId = entry.EffectId,
            _loadedEffectName = entry.EffectName,
            _loadedDisplayText = displayEffect.Trim()
        };
    }

    public int? LoadedEffectId => _loadedEffectId;

    internal bool TryGetUnchangedLoadedEffect(out int effectId, out string effectName)
    {
        if (_loadedEffectId is > 0
            && !string.IsNullOrWhiteSpace(_loadedEffectName)
            && string.Equals(_effectText.Trim(), _loadedDisplayText, StringComparison.Ordinal))
        {
            effectId = _loadedEffectId.Value;
            effectName = _loadedEffectName;
            return true;
        }
        effectId = 0;
        effectName = string.Empty;
        return false;
    }

    public string EffectText
    {
        get => _effectText;
        set => SetProperty(ref _effectText, value ?? string.Empty);
    }

    public string MinTurnsText
    {
        get => _minTurnsText;
        set => SetProperty(ref _minTurnsText, value ?? string.Empty);
    }

    public string StepText
    {
        get => _stepText;
        set => SetProperty(ref _stepText, value ?? string.Empty);
    }

    public string PreviewStatus
    {
        get => _previewStatus;
        set => SetProperty(ref _previewStatus, value ?? string.Empty);
    }
}

/// <summary>
/// Testable view-model for the per-account multi-effect mood editor.
/// Reads/writes <c>&lt;stateRoot&gt;/accounts/&lt;role&gt;/moods.json</c> via <see cref="MoodStore"/> and evaluates
/// previews strictly offline against cached status and inventory (zero HTTP requests).
/// </summary>
public sealed class MoodEditorViewModel : DesktopViewModel
{
    private readonly string _stateRoot;
    private readonly KoLmafiaCatalog? _catalog;
    private readonly GameData? _data;
    private AccountRole _role;
    private string _profileName = MoodStore.DefaultProfileName;
    private string _statusMessage = "Add buffs to maintain during adventure runs or apply now.";
    private bool _hasError;
    private string? _loadError;

    public MoodEditorViewModel(string stateRoot, KoLmafiaCatalog? catalog = null, GameData? data = null)
    {
        if (string.IsNullOrWhiteSpace(stateRoot))
            throw new ArgumentException("A state root directory is required.", nameof(stateRoot));
        _stateRoot = stateRoot;
        _catalog = catalog;
        _data = data;
    }

    public AccountRole Role => _role;

    public string ProfileName
    {
        get => _profileName;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? MoodStore.DefaultProfileName : value.Trim();
            SetProperty(ref _profileName, normalized);
        }
    }

    public ObservableCollection<MoodRowViewModel> Rows { get; } = new();

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value ?? string.Empty);
    }

    public bool HasError
    {
        get => _hasError;
        set => SetProperty(ref _hasError, value);
    }

    public bool HasLoadError => _loadError is not null;

    public string? LoadError => _loadError;

    private void SetLoadError(string? message)
    {
        if (string.Equals(_loadError, message, StringComparison.Ordinal)) return;
        _loadError = message;
        OnPropertyChanged(nameof(HasLoadError));
        OnPropertyChanged(nameof(LoadError));
    }

    public MoodStore StoreForCurrentRole()
        => MoodStore.ForAccount(_stateRoot, DesktopAccounts.IdOf(_role));

    public void LoadForRole(AccountRole role, string? profileName = null)
    {
        _role = role;
        if (!string.IsNullOrWhiteSpace(profileName))
            ProfileName = profileName;
        OnPropertyChanged(nameof(Role));
        Rows.Clear();
        SetLoadError(null);
        HasError = false;
        try
        {
            var store = StoreForCurrentRole();
            var profile = store.GetProfile(_profileName);
            foreach (var entry in profile.Entries)
            {
                Rows.Add(MoodRowViewModel.FromEntry(entry, _catalog, _data));
            }
            StatusMessage = Rows.Count == 0
                ? $"No mood effects saved for {role} ({profile.Name})."
                : $"Loaded {Rows.Count} mood effect(s) for {role} ({profile.Name}).";
        }
        catch (Exception ex) when (ex is MoodStoreException or ArgumentException)
        {
            SetLoadError(ex.Message);
            HasError = true;
            StatusMessage = ex.Message;
        }
    }

    public MoodRowViewModel AddRow(string effectText = "", int minTurns = 5, string stepText = "")
    {
        var row = new MoodRowViewModel(effectText, minTurns, stepText);
        Rows.Add(row);
        if (!HasLoadError)
            HasError = false;
        return row;
    }

    public void RemoveRow(MoodRowViewModel row)
    {
        if (Rows.Remove(row) && !HasLoadError)
            HasError = false;
    }

    public bool TryBuildProfile(out MoodProfile? profile, out string? error)
    {
        profile = null;
        error = null;

        if (_loadError is not null)
        {
            // Check whether the underlying file on disk has been repaired; if not, keep failing closed.
            try
            {
                _ = StoreForCurrentRole().GetProfile(_profileName);
                if (Rows.Count == 0)
                    LoadForRole(_role, _profileName);
                else
                    SetLoadError(null);
            }
            catch (Exception ex) when (ex is MoodStoreException or ArgumentException)
            {
                SetLoadError(ex.Message);
                error = _loadError;
                return false;
            }

            if (_loadError is not null)
            {
                error = _loadError;
                return false;
            }
        }

        return TryBuildProfileFromRows(out profile, out error);
    }

    private bool TryBuildProfileFromRows(out MoodProfile? profile, out string? error)
    {
        profile = null;
        error = null;
        try
        {
            MoodStore.ValidateIdentifier(_profileName, nameof(ProfileName));
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        var entries = new List<MoodEntry>();
        for (var i = 0; i < Rows.Count; i++)
        {
            var row = Rows[i];
            if (string.IsNullOrWhiteSpace(row.EffectText) && string.IsNullOrWhiteSpace(row.StepText))
                continue;
            if (!int.TryParse(row.MinTurnsText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minTurns) || minTurns < 1)
            {
                error = $"Row {i + 1}: minimum turns must be a whole number >= 1.";
                return false;
            }
            try
            {
                var effect = ResolveRowEffect(row);
                var step = MoodParser.ParseStep(row.StepText, _catalog, _data);
                entries.Add(new MoodEntry(effect.Id, effect.Name, minTurns, step.Kind, step.Id, step.Times));
            }
            catch (ArgumentException ex)
            {
                error = $"Row {i + 1}: {ex.Message}";
                return false;
            }
        }

        try
        {
            MoodCompiler.ValidateEntries(entries);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        profile = new MoodProfile(_profileName, entries);
        return true;
    }

    private MoodParser.ResolvedEffect ResolveRowEffect(MoodRowViewModel row)
    {
        try
        {
            return MoodParser.ResolveEffect(row.EffectText, _catalog);
        }
        catch (ArgumentException) when (row.TryGetUnchangedLoadedEffect(out var loadedId, out var loadedName))
        {
            // Preserves custom non-catalog effect IDs loaded from moods.json when the user did not edit EffectText.
            return new MoodParser.ResolvedEffect(loadedId, loadedName);
        }
    }

    public bool Save()
    {
        if (!TryBuildProfileFromRows(out var profile, out var error))
        {
            HasError = true;
            StatusMessage = error!;
            return false;
        }
        try
        {
            StoreForCurrentRole().Save(profile!);
            SetLoadError(null);
            HasError = false;
            StatusMessage = $"Saved {profile!.Entries.Count} mood effect(s) for {_role} ({profile.Name}).";
            return true;
        }
        catch (Exception ex) when (ex is MoodStoreException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (ex is MoodStoreException)
                SetLoadError(ex.Message);
            HasError = true;
            StatusMessage = ex.Message;
            return false;
        }
    }

    /// <summary>Strictly offline preview against already-cached status and inventory (zero HTTP requests).</summary>
    public IReadOnlyList<MoodEntryPreview>? Preview(Status? lastStatus, Inventory? lastInventory)
    {
        if (!TryBuildProfile(out var profile, out var error))
        {
            HasError = true;
            StatusMessage = error!;
            return null;
        }

        var activeRows = Rows
            .Where(r => !string.IsNullOrWhiteSpace(r.EffectText) || !string.IsNullOrWhiteSpace(r.StepText))
            .ToArray();

        if (profile!.Entries.Count == 0)
        {
            HasError = false;
            StatusMessage = "Mood is empty; nothing to maintain.";
            return Array.Empty<MoodEntryPreview>();
        }

        if (lastStatus is null)
        {
            foreach (var row in activeRows) row.PreviewStatus = "no status";
            HasError = false;
            StatusMessage = "No cached character status yet. Refresh or sign in to preview.";
            return Array.Empty<MoodEntryPreview>();
        }

        var previews = MoodExecutor.Evaluate(profile, lastStatus, lastInventory, _data, _catalog);
        for (var i = 0; i < Math.Min(activeRows.Length, previews.Count); i++)
        {
            var p = previews[i];
            activeRows[i].PreviewStatus = FormatVerdict(p);
        }

        var okCount = previews.Count(p => p.Verdict == "ok");
        var needCount = previews.Count(p => p.Verdict is "needs-cast" or "needs-item");
        var blockedCount = previews.Count(p => p.Verdict is "no-mp" or "no-item" or "unknown-skill");
        HasError = blockedCount > 0;
        StatusMessage = $"Preview (cached): {okCount} ok · {needCount} to renew"
            + (blockedCount > 0 ? $" · {blockedCount} blocked (low MP/item)" : string.Empty);
        return previews;
    }

    internal static string FormatVerdict(MoodEntryPreview preview) => preview.Verdict switch
    {
        "ok" => $"ok ({preview.CurrentTurns}t)",
        "needs-cast" => $"cast ({preview.CurrentTurns}t)",
        "needs-item" => $"use ({preview.CurrentTurns}t)",
        "no-mp" => $"no MP ({preview.CurrentTurns}t)",
        "no-item" => $"no item ({preview.CurrentTurns}t)",
        "unknown-skill" => $"unknown skill ({preview.CurrentTurns}t)",
        _ => preview.Verdict
    };
}
