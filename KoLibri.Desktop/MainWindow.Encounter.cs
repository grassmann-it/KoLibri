using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;


namespace KoLibri.Desktop;

public partial class MainWindow
{
    private void WireEncounterBrowser(
        Func<Action<string>, EncounterBrowserPane>? createEncounterPane, string? tokenDirectory)
    {
        var catalogDir = Path.Combine(
            AppContext.BaseDirectory,
            "external", "kolmafia-data");
        if (!Directory.Exists(catalogDir))
            return;

        _encounterBrowser = createEncounterPane?.Invoke(UpdateEncounterStatus)
            ?? new EncounterBrowserPane(_live.Accounts, UpdateEncounterStatus);
        try
        {
            _encounterBrowser.Initialise(catalogDir, tokenDirectory);
            _encounterBrowser.SelectAccount(_selectedRole);
            _encounterBrowser.OperationChanged += UpdateEncounterActions;
            _encounterBrowser.RefreshSidebarAfterOperationAsync = token => RefreshSidebarAsync(forceRefresh: true, token);
        }
        catch (Exception exception)
        {
            UpdateEncounterStatus($"Catalog could not be loaded: {exception.Message}");
            return;
        }

        if (_encounterLocationsGrid is not null && _encounterBrowser.Browser is { } catalogBrowser)
        {
            _encounterMonstersGrid!.ItemsSource = catalogBrowser.Monsters;
            _encounterActionsGrid!.ItemsSource = catalogBrowser.Actions;
            // The picker holds every catalog location (the browser's own filter stays empty).
            _locationPicker = new LocationPickerViewModel(catalogBrowser.Locations.ToList(),
                _settings.GetFavoriteLocations(_selectedRole), _settings.GetRecentLocations(_selectedRole));
            _locationPicker.ListsChanged += (_, _) => SaveLocationPickerLists();
            _locationPicker.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(LocationPickerViewModel.SelectedLocation)) return;
                catalogBrowser.SelectedLocation = _locationPicker.SelectedLocation;
                UpdateEncounterActions();
            };
            _adventuresView?.AttachLocationPicker(_locationPicker);
            _adventuresView?.AttachStopItemCatalog(_catalog ?? _encounterBrowser.Catalog);
            if (_adventuresView is not null)
                // Enter in the picker: the location is set; go on to the run buttons.
                _adventuresView.LocationChosen = _ => this.FindControl<Button>("EncounterBatchStart")?.Focus();
        }

        if (_encounterMonstersGrid is not null)
        {
            _encounterMonstersGrid.SelectionChanged += (_, _) =>
            {
                if (_encounterBrowser?.Browser is { } browser
                    && _encounterMonstersGrid.SelectedItem is EncounterBrowserMonsterRow monster)
                {
                    browser.SelectedMonster = monster;
                }
            };
        }

        if (_encounterStartButton is not null)
            _encounterStartButton.Click += async (_, _) =>
            {
                if (_locationPicker?.SelectedLocation is { } row)
                    await StartLocationAsync(row, 1);
                else
                    UpdateEncounterStatus("Select a location in the list first.");
                RefreshEncounterStepLog();
            };

        if (this.FindControl<NumericUpDown>("EncounterBatchTurns") is { } budget)
            budget.PropertyChanged += (_, e) =>
            {
                if (e.Property == NumericUpDown.TextProperty) UpdateEncounterActions();
            };

        if (this.FindControl<Button>("EncounterBatchStart") is { } runTurns)
            runTurns.Click += async (_, _) =>
            {
                if (_locationPicker?.SelectedLocation is not { } row)
                {
                    UpdateEncounterStatus("Select a location in the list first.");
                    return;
                }
                await StartLocationAsync(row, int.MaxValue);
                RefreshEncounterStepLog();
            };

        if (this.FindControl<Button>("EncounterBatchContinue") is { } continueTurns)
            continueTurns.Click += async (_, _) =>
            {
                if (_moodApplying)
                {
                    UpdateEncounterActions();
                    UpdateEncounterStatus("Wait for mood apply to finish before starting an adventure.");
                    return;
                }
                await _encounterBrowser.RunJobAsync(null, new AdventureJob(
                    0, null, _autoCombat.MaxRounds, _autoCombat.AbortHpPercent));
                RefreshEncounterStepLog();
            };

        if (_encounterSubmitButton is not null)
            _encounterSubmitButton.Click += async (_, _) =>
            {
                if (_encounterActionsGrid?.SelectedItem is EncounterBrowserActionRow row)
                    await _encounterBrowser.SubmitStepAsync(row);
                else
                    UpdateEncounterStatus("Pick an action in the Actions list first.");
                RefreshEncounterStepLog();
            };

        if (this.FindControl<Button>("EncounterRecheckButton") is { } recheck)
            recheck.Click += async (_, _) =>
            {
                await _encounterBrowser.RecheckAsync();
                RefreshEncounterStepLog();
            };

        if (_encounterEndButton is not null)
            _encounterEndButton.Click += (_, _) =>
            {
                _encounterBrowser.EndSession();
                RefreshEncounterStepLog();
            };

        if (_encounterActionsGrid is not null)
            _encounterActionsGrid.SelectionChanged += (_, _) => UpdateEncounterActions();
        WireMoodEditor();
        UpdateEncounterActions();
        WireDecisionPanel();
        if (_adventuresView is not null)
        {
            _adventuresView.AdventureHere = (target, turns) => _ = AdventureAtAsync(target, turns);
            _adventuresView.CurrentJob = () => ReadAdventureTurns() is { } turns
                ? AdventureJob.TryCreate(turns, this.FindControl<TextBox>("EncounterBatchItem")?.Text, 0, 0, out _,
                    _catalog ?? _encounterBrowser?.Catalog)
                : null;
        }
    }

    private const string AdventureTurnsRequired = "Enter a whole number from 1 to 1,000.";
    internal const string SpecialRouteMessage = "This location cannot be started directly (special route).";

    internal static string? ResolveStartProblem(
        EncounterBrowserLocationRow? location,
        string? loginProblem,
        bool hasPane,
        bool isIdle,
        bool hasActiveSession,
        bool isMoodApplying = false)
        => location is { Snarfblat: <= 0 }
            ? SpecialRouteMessage
            : loginProblem
            ?? (!hasPane ? "The adventure catalog is not loaded."
                : isMoodApplying ? "Wait for mood apply to finish before starting an adventure."
                : !isIdle ? "Wait for the current adventure operation to finish."
                : hasActiveSession ? "Resolve the current adventure before starting another one."
                : location is null ? "Select an adventure location." : null);

    private int? ReadAdventureTurns()
        => this.FindControl<NumericUpDown>("EncounterBatchTurns") is { } field
            && int.TryParse(field.Text, field.ParsingNumberStyle, field.NumberFormat, out var turns)
            && turns is >= 1 and <= 1000 ? turns : null;

    /// <summary>
    /// Starts one adventure (turns = 1, "Adventure here") or the form's job at a location. The
    /// location menu and the Run turns button both end up here, so they run the same job.
    /// </summary>
    private async Task StartLocationAsync(EncounterBrowserLocationRow row, int turns, bool batchRun = false)
    {
        if (row.Snarfblat <= 0)
        {
            UpdateEncounterStatus(SpecialRouteMessage);
            return;
        }
        if (AdventureLoginProblem() is { } problem)
        {
            UpdateEncounterActions();
            UpdateEncounterStatus(problem);
            return;
        }
        if (_encounterBrowser is null) { UpdateEncounterStatus("The adventure catalog is not loaded."); return; }
        if (_moodApplying)
        {
            UpdateEncounterActions();
            UpdateEncounterStatus("Wait for mood apply to finish before starting an adventure.");
            return;
        }
        if (_encounterBrowser.IsOperating || _encounterBrowser.Session is not { IsSessionActive: false } session)
        {
            UpdateEncounterStatus("Resolve the current adventure before starting another one.");
            return;
        }
        var role = _selectedRole;
        session.AccessObserved = (snarfblat, accessible, reason) => ObserveLocationAccess(role, session, snarfblat, accessible, reason);
        var viaJob = turns > 1;
        if (!viaJob && batchRun)
        {
            // A one-turn batch with a stop item must keep the inventory pre-check of RunJobAsync.
            viaJob = AdventureJob.TryCreate(1, this.FindControl<TextBox>("EncounterBatchItem")?.Text, 0, 0, out _,
                _catalog ?? _encounterBrowser?.Catalog) is { ItemId: { Length: > 0 } };
        }
        if (!viaJob)
        {
            _locationPicker?.MarkUsed(row.LocationId);
            _encounterBrowser.ApplyApprovalToken(Guid.NewGuid().ToString("N"));
            await _encounterBrowser.StartAdventureAsync(row);
            return;
        }
        if (ReadAdventureTurns() is not { } budget)
        {
            UpdateEncounterStatus(AdventureTurnsRequired);
            return;
        }
        var job = AdventureJob.TryCreate(budget, this.FindControl<TextBox>("EncounterBatchItem")?.Text,
            _autoCombat.MaxRounds, _autoCombat.AbortHpPercent, out var error, _catalog ?? _encounterBrowser?.Catalog);
        if (job is null)
        {
            UpdateEncounterStatus(error ?? "The adventure settings are not valid.");
            return;
        }
        await LoadCombatCatalogAsync(CancellationToken.None);
        if (!_autoCombat.TryBuildFarmOptions(out var farm, out var farmError))
        {
            UpdateEncounterStatus($"Auto-combat farm settings (Settings → Combat): {farmError}");
            return;
        }
        if (_autoCombat.MaintainMood && _moodEditor is not null)
        {
            if (!_moodEditor.TryBuildProfile(out var moodProfile, out var moodError))
            {
                UpdateEncounterStatus($"Mood settings: {moodError}");
                return;
            }
            farm = farm! with { Mood = moodProfile, MoodGameData = _accounts.Client.Data };
        }
        job = job with { CombatRules = _autoCombat.BuildBatchPolicy(), Farm = farm };
        _locationPicker?.MarkUsed(row.LocationId);
        _encounterBrowser.ApplyApprovalToken(Guid.NewGuid().ToString("N"));
        await _encounterBrowser.RunJobAsync(row, job);
    }

    private async Task AdventureAtAsync(ContextMenus.LocationMenuTarget target, int turns)
    {
        var row = _locationPicker?.Find(target.LocationId);
        if (row is null)
        {
            UpdateEncounterStatus($"{target.Name} is not in the location catalog.");
            return;
        }
        _locationPicker!.Select(row.LocationId);
        await StartLocationAsync(row, turns, target.IsBatchRun);
        RefreshEncounterStepLog();
    }

    /// <summary>An access result a start already read: the picker grays the location out when it is locked.</summary>
    private void ObserveLocationAccess(
        AccountRole role, EncounterBrowserSessionViewModel session, int snarfblat, bool accessible, string? reason)
        => Dispatcher.UIThread.Post(() =>
        {
            // The post is delayed: an account switch or a new session in between must not gray out another account's picker.
            if (!IsCurrentAccessContext(role, _selectedRole, session, _encounterBrowser?.Session)) return;
            _locationPicker?.SetAccess(snarfblat, accessible, reason);
        });

    internal static bool IsCurrentAccessContext(
        AccountRole role, AccountRole selectedRole, EncounterBrowserSessionViewModel? session, EncounterBrowserSessionViewModel? currentSession)
        => role == selectedRole && session is not null && ReferenceEquals(session, currentSession);

    private DateTimeOffset? _mainStatObservedAt;

    /// <summary>
    /// The one writer of the picker's main stat: a status older than the one already applied never overwrites a
    /// newer value; a null status (signed out / expired) clears it.
    /// </summary>
    private void ApplyCharacterMainStat(AccountRole role, Status? status)
    {
        if (role != _selectedRole) return;
        if (status is null)
        {
            _mainStatObservedAt = null;
            _locationPicker?.SetCharacterMainStat(null);
            return;
        }
        if (!ShouldApplyMainStat(_mainStatObservedAt, status.FetchedAt)) return;
        _mainStatObservedAt = status.FetchedAt;
        _locationPicker?.SetCharacterMainStat(BuffedMainStatOf(status));
    }

    internal static bool ShouldApplyMainStat(DateTimeOffset? appliedAt, DateTimeOffset incomingAt)
        => appliedAt is null || incomingAt >= appliedAt.Value;

    /// <summary>Updates the picker's owned access-item cache when inventory changes for the active role.</summary>
    private void SyncLocationPickerInventory(AccountRole role, IEnumerable<DesktopInventoryItem>? items)
    {
        if (role != _selectedRole || _locationPicker is null) return;
        _locationPicker.SetOwnedInventoryItems(items?
            .Where(item => item.Quantity > 0 && !string.IsNullOrWhiteSpace(item.Name))
            .Select(item => item.Name));
    }

    /// <summary>Derives the active character's current buffed main stat (max buffed Muscle/Mysticality/Moxie).</summary>
    internal static int? BuffedMainStatOf(Status? status)
    {
        if (status is null) return null;
        int? max = null;
        foreach (var stat in new[] { status.Muscle, status.Mysticality, status.Moxie })
        {
            if (stat is { Buffed: > 0 } value && (max is null || value.Buffed > max.Value))
                max = value.Buffed;
        }
        return max;
    }

    /// <summary>Saves the picker's favorites and recent list for the active role into the desktop settings.</summary>
    private void SaveLocationPickerLists()
    {
        if (_locationPicker is null) return;
        try
        {
            var fresh = _settingsStore.Load();
            fresh.SetFavoriteLocations(_selectedRole, _locationPicker.Favorites);
            fresh.SetRecentLocations(_selectedRole, _locationPicker.Recent);
            _settingsStore.Save(fresh);
            _settings.SetFavoriteLocations(_selectedRole, _locationPicker.Favorites);
            _settings.SetRecentLocations(_selectedRole, _locationPicker.Recent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            UpdateEncounterStatus($"Favorites could not be saved: {e.Message}");
        }
    }

    /// <summary>Screenshot QA only: shows a choice in the decision panel without any request.</summary>
    public void ShowDecisionForQa(NeedsDecisionInfo info)
    {
        _encounterBrowser?.Session?.Decisions.Show(info);
        SyncDecisionPanel();
    }

    private AdventureDecisionController? _boundDecisions;

    private void WireDecisionPanel()
    {
        if (this.FindControl<ItemsControl>("DecisionOptions") is { } options)
            options.AddHandler(Button.ClickEvent, async (_, e) =>
            {
                if (e.Source is Button { Tag: int number } && _encounterBrowser is not null)
                {
                    await _encounterBrowser.SubmitDecisionAsync(number);
                    RefreshEncounterStepLog();
                    SyncDecisionPanel();
                }
            });
        if (this.FindControl<Button>("DecisionApplyPolicy") is { } apply)
            apply.Click += async (_, _) =>
            {
                if (_encounterBrowser is null) return;
                await _encounterBrowser.ApplyPolicyAsync();
                SyncDecisionPanel();
            };
        if (this.FindControl<Button>("DecisionRefresh") is { } refresh)
            refresh.Click += async (_, _) =>
            {
                if (_encounterBrowser is null) return;
                await _encounterBrowser.RefreshDecisionAsync();
                SyncDecisionPanel();
            };
    }

    /// <summary>Mirrors the session's open choice into the panel; re-binds when the account changed.</summary>
    private void SyncDecisionPanel()
    {
        if (this.FindControl<Border>("DecisionPanel") is not { } panel) return;
        var decisions = _encounterBrowser?.Session?.Decisions;
        if (!ReferenceEquals(decisions, _boundDecisions))
        {
            if (_boundDecisions is not null) _boundDecisions.PropertyChanged -= OnDecisionChanged;
            _boundDecisions = decisions;
            if (decisions is not null) decisions.PropertyChanged += OnDecisionChanged;
            if (this.FindControl<ItemsControl>("DecisionOptions") is { } list) list.ItemsSource = decisions?.Options;
        }
        panel.IsVisible = decisions?.IsVisible == true;
        if (this.FindControl<Button>("DecisionRefresh") is { } refresh)
            refresh.IsVisible = decisions is { IsChoiceOpen: true, IsFightOpen: false };
        if (decisions is null) return;
        if (this.FindControl<TextBlock>("DecisionTitle") is { } title)
            title.Text = decisions.IsFightOpen ? "Open fight"
                : decisions.ChoiceId is null ? "Open choice"
                : $"Choice {decisions.ChoiceId}{(string.IsNullOrWhiteSpace(decisions.Title) ? "" : " · " + decisions.Title)}";
        if (this.FindControl<TextBlock>("DecisionMessage") is { } message) message.Text = decisions.Message;
        if (this.FindControl<Button>("DecisionApplyPolicy") is { } apply) apply.IsEnabled = decisions.ChoiceId is not null;
    }

    private void OnDecisionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateEncounterActions);

    private void UpdateEncounterStatus(string message)
    {
        SyncDecisionPanel();
        if (_encounterStatusText is not null)
            _encounterStatusText.Text = $"{DateTime.Now:HH:mm:ss} · {message}";
        SetStatus(message);
        _log.Adventure(message);
    }

    private void UpdateEncounterActions()
    {
        SyncDecisionPanel();
        var pane = _encounterBrowser;
        var session = pane?.Session;
        var idle = pane is { IsOperating: false };
        var location = _locationPicker?.SelectedLocation;
        var turns = ReadAdventureTurns();
        var startProblem = ResolveStartProblem(
            location,
            AdventureLoginProblem(),
            hasPane: pane is not null,
            isIdle: idle,
            hasActiveSession: session is not { IsSessionActive: false },
            isMoodApplying: _moodApplying);
        var canFight = idle && session?.CanFight == true;
        if (this.FindControl<TextBlock>("EncounterBatchStartLabel") is { } label)
        {
            var run = turns switch { 1 => "Run 1 turn", { } count => $"Run {count} turns", _ => "Run turns" };
            label.Text = location is null ? run : $"{run} at {location.DisplayName}";
        }
        SetStartButton("EncounterBatchStart", startProblem ?? (turns is null ? AdventureTurnsRequired : null));
        SetStartButton("EncounterStartButton", startProblem);
        SetEnabled("EncounterBatchContinue", idle && !_moodApplying && session?.CanContinue == true);
        SetEnabled("EncounterSubmitButton", idle && session?.CanSubmit == true && _encounterActionsGrid?.SelectedItem is EncounterBrowserActionRow);
        SetEnabled("EncounterRecheckButton", idle && session?.CanRecheck == true);
        SetEnabled("EncounterFightButton", canFight);
        SetEnabled("CombatRunButton", canFight);
        SetEnabled("EncounterEndButton", pane?.IsOperating == true || session is { IsSessionActive: true } or { HasRemainingTurns: true });
        UpdateMoodApplyButton(idle, session);

        void SetEnabled(string name, bool enabled)
        {
            if (this.FindControl<Button>(name) is { } button) button.IsEnabled = enabled;
        }

        void SetStartButton(string name, string? problem)
        {
            if (this.FindControl<Button>(name) is not { } button) return;
            button.IsEnabled = problem is null;
            ToolTip.SetTip(button, problem);
            Avalonia.Automation.AutomationProperties.SetHelpText(button, problem);
        }
    }

    private string? AdventureLoginProblem() => _adventureLogin switch
    {
        { IsExpired: false } => null,
        not null => "The KoL session has expired. Sign in again in Settings.",
        _ => _adventureLoginProblem ?? $"Checking the {_selectedRole} session…"
    };

    private void RefreshEncounterStepLog()
    {
        UpdateEncounterActions();
        if (_encounterStepLogText is null || _encounterBrowser?.Session is not { } session) return;
        foreach (var entry in session.StepLog.OrderBy(entry => entry.At))
        {
            var line = $"{entry.Kind} {entry.Status} {entry.StopReason}";
            if (_loggedSteps.Add($"{entry.At:O}|{line}")) _log.Adventure(line);
        }
        // Step entries also carry an internal correlation ID, which the activity panel omits.
        var lines = session.StepLog.Take(10).Select(entry =>
            $"{entry.At:HH:mm:ss} {entry.Kind} {entry.Status} {entry.StopReason}");
        _encounterStepLogText.Text = string.Join("\n",
            new[] { session.LastEncounterSummary }.OfType<string>().Concat(lines));
    }

    // ------------------------------------------------------------------ mood editor

    private MoodEditorViewModel? _moodEditor;
    private CancellationTokenSource? _moodApplyCts;
    private bool _moodApplying;
    private bool _syncingMoodCheck;

    private string MoodStateRoot()
        => _accounts.Client.Options.StateDirectory ?? MoodStore.DefaultRoot();

    private void WireMoodEditor()
    {
        _moodEditor = new MoodEditorViewModel(MoodStateRoot(), _catalog ?? _encounterBrowser?.Catalog, _accounts.Client.Data);
        _moodEditor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MoodEditorViewModel.StatusMessage))
                SyncMoodStatusText();
        };

        if (this.FindControl<ItemsControl>("MoodRowsControl") is { } rows)
        {
            rows.ItemsSource = _moodEditor.Rows;
            rows.AddHandler(Button.ClickEvent, (_, e) =>
            {
                if (e.Source is Button { Tag: MoodRowViewModel row })
                {
                    _moodEditor.RemoveRow(row);
                    e.Handled = true;
                }
            });
        }

        if (this.FindControl<CheckBox>("MaintainMoodCheck") is { } check)
        {
            _syncingMoodCheck = true;
            check.IsChecked = _autoCombat.MaintainMood;
            _syncingMoodCheck = false;
            check.IsCheckedChanged += (_, _) =>
            {
                if (_syncingMoodCheck) return;
                _autoCombat.MaintainMood = check.IsChecked == true;
                SaveMoodToggleSetting();
            };
            _autoCombat.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AutoCombatViewModel.MaintainMood))
                {
                    _syncingMoodCheck = true;
                    check.IsChecked = _autoCombat.MaintainMood;
                    _syncingMoodCheck = false;
                }
                else if (e.PropertyName == nameof(AutoCombatViewModel.MoodProfile))
                {
                    ReloadMoodForSelectedRole();
                }
            };
        }

        if (this.FindControl<Button>("MoodAddButton") is { } add)
            add.Click += (_, _) => _moodEditor.AddRow();
        if (this.FindControl<Button>("MoodSaveButton") is { } save)
            save.Click += (_, _) => _moodEditor.Save();
        if (this.FindControl<Button>("MoodPreviewButton") is { } preview)
            preview.Click += (_, _) => _moodEditor.Preview(_lastCharpaneStatus, CachedInventoryForMoodPreview());
        if (this.FindControl<Button>("MoodApplyNowButton") is { } apply)
            apply.Click += async (_, _) => await ApplyMoodNowAsync();

        ReloadMoodForSelectedRole();
    }

    private void ReloadMoodForSelectedRole()
    {
        if (_moodEditor is null) return;
        _moodEditor.LoadForRole(_selectedRole, _autoCombat.MoodProfile);
        SyncMoodStatusText();
    }

    private void SyncMoodStatusText()
    {
        if (this.FindControl<TextBlock>("MoodStatusText") is { } text && _moodEditor is not null)
            text.Text = _moodEditor.StatusMessage;
    }

    private void CancelMoodApply()
    {
        var cts = _moodApplyCts;
        _moodApplyCts = null;
        try { cts?.Cancel(); } catch { }
    }

    internal static bool HasOpenEncounterOrDecision(EncounterBrowserSessionViewModel? session, bool decisionPanelVisible = false)
        => session is { IsSessionActive: true }
           || session?.CurrentEncounter is FightEncounter or ChoiceEncounter
           || session?.Decisions is { IsVisible: true }
           || decisionPanelVisible;

    internal static string? ResolveMoodApplyProblem(
        string? loginProblem,
        bool isIdle,
        EncounterBrowserSessionViewModel? session,
        bool isMoodApplying,
        bool decisionPanelVisible = false)
        => loginProblem
           ?? (!isIdle ? "Wait for the current adventure operation to finish."
               : HasOpenEncounterOrDecision(session, decisionPanelVisible) ? "Resolve the open encounter before applying mood."
               : isMoodApplying ? "Mood is already being applied."
               : null);

    private void UpdateMoodApplyButton(bool idle, EncounterBrowserSessionViewModel? session)
    {
        if (this.FindControl<Button>("MoodApplyNowButton") is not { } button) return;
        var decisionVisible = this.FindControl<Border>("DecisionPanel")?.IsVisible == true;
        var problem = ResolveMoodApplyProblem(AdventureLoginProblem(), idle, session, _moodApplying, decisionVisible);
        button.IsEnabled = problem is null;
        ToolTip.SetTip(button, problem ?? "Cast/use any mood buffs below their minimum turns now.");
        Avalonia.Automation.AutomationProperties.SetHelpText(button, problem ?? "Apply mood now");
    }

    private Inventory? CachedInventoryForMoodPreview()
    {
        if (_inventory?.LoadedAt is not { } loadedAt) return null;
        var items = new List<InventoryItem>();
        foreach (var row in _inventory.AllItems)
        {
            if (int.TryParse(row.ItemId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0)
                items.Add(new InventoryItem(new ItemRef(id), row.Name, row.Quantity));
        }
        return new Inventory(items, loadedAt);
    }

    private void SaveMoodToggleSetting()
    {
        try
        {
            var fresh = _settingsStore.Load();
            fresh.Combat = fresh.Combat with { MaintainMood = _autoCombat.MaintainMood, MoodProfile = _autoCombat.MoodProfile };
            _settingsStore.Save(fresh);
            _settings.Combat = fresh.Combat;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _moodEditor!.StatusMessage = $"Could not save mood setting: {ex.Message}";
        }
    }

    private async Task ApplyMoodNowAsync()
    {
        if (_moodEditor is null || _moodApplying) return;
        var paneIdle = _encounterBrowser is not { IsOperating: true };
        var decisionVisible = this.FindControl<Border>("DecisionPanel")?.IsVisible == true;
        if (ResolveMoodApplyProblem(AdventureLoginProblem(), paneIdle, _encounterBrowser?.Session, _moodApplying, decisionVisible) is { } blockProblem)
        {
            _moodEditor.StatusMessage = blockProblem;
            UpdateEncounterActions();
            return;
        }
        if (!_moodEditor.TryBuildProfile(out var profile, out var error))
        {
            _moodEditor.HasError = true;
            _moodEditor.StatusMessage = error!;
            return;
        }
        if (profile!.Entries.Count == 0)
        {
            _moodEditor.StatusMessage = "Mood is empty; nothing to apply.";
            return;
        }

        var role = _selectedRole;
        CancelMoodApply();
        using var localCts = new CancellationTokenSource();
        _moodApplyCts = localCts;
        _moodApplying = true;
        UpdateEncounterActions();
        try
        {
            await RunBusyOperationAsync("Applying mood", busyToken => RunMoodApplyBodyAsync(
                role,
                () => _selectedRole,
                profile,
                busyToken,
                localCts.Token,
                ct => _live.RequireSessionAsync(role, "apply mood", ct),
                _moodEditor,
                SetStatus), forceSidebarRefresh: true);
        }
        finally
        {
            if (ReferenceEquals(_moodApplyCts, localCts)) _moodApplyCts = null;
            _moodApplying = false;
            UpdateEncounterActions();
        }
    }

    internal static async Task RunMoodApplyBodyAsync(
        AccountRole startedRole,
        Func<AccountRole> activeRole,
        MoodProfile profile,
        CancellationToken busyToken,
        CancellationToken localCancelToken,
        Func<CancellationToken, Task<KolibriSession>> openSession,
        MoodEditorViewModel editor,
        Action<string> setStatus)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(busyToken, localCancelToken);
        try
        {
            var session = await openSession(linked.Token);
            if (localCancelToken.IsCancellationRequested || startedRole != activeRole()) return;
            var result = await MoodExecutor.ApplyNowAsync(session, profile, ct: linked.Token);
            if (localCancelToken.IsCancellationRequested || startedRole != activeRole()) return;
            editor.HasError = !result.Satisfied;
            editor.StatusMessage = result.Satisfied
                ? result.Steps.Count == 0
                    ? "Mood already satisfied (0 steps needed)."
                    : $"Mood satisfied ({result.Steps.Count} step(s) executed)."
                : result.StopReason ?? "Mood apply stopped before all buffs were active.";
            setStatus(editor.StatusMessage);
        }
        catch (OperationCanceledException) when (localCancelToken.IsCancellationRequested && !busyToken.IsCancellationRequested)
        {
            if (startedRole == activeRole())
            {
                editor.HasError = false;
                editor.StatusMessage = "Mood apply cancelled.";
            }
            setStatus("Applying mood cancelled.");
        }
    }
}
