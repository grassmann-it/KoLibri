using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KoLibri.Desktop.ContextMenus;

namespace KoLibri.Desktop;

public sealed record CharacterStoredItemRow(int ItemId, bool InCloset, string Label);

public sealed record EquipmentSlotRow(string Label, string Name);

public partial class MainWindow
{
    public async void OpenFriarsClick(object? sender, RoutedEventArgs e)
        => await RunFriarsAsync(null);

    public async void FriarRitualClick(object? sender, RoutedEventArgs e)
        => await RunFriarsAsync(new PerformFriarRitual());

    public async void FriarBlessingClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && Enum.TryParse<FriarBlessing>(button.Tag?.ToString(), out var blessing))
            await RunFriarsAsync(new RequestFriarBlessing(blessing));
    }

    private Task RunFriarsAsync(CharacterCommand? action)
    {
        if (action is not null && _encounterBrowser?.Session?.IsSessionActive == true)
        {
            SetStatus("Finish the current adventure before visiting a Friar.");
            return Task.CompletedTask;
        }
        var role = _selectedRole;
        var inventory = _inventory;
        return RunBusyOperationAsync("Deep Fat Friars", async token =>
        {
            var session = await _live.RequireSessionAsync(role, "visit the Friars", token);
            var page = await DesktopCharacterActions.ReadFriarsAsync(session, token);
            if (!ReferenceEquals(inventory, _inventory)) return;
            if (action is PerformFriarRitual && page != FriarsPageState.ReadyForRitual ||
                action is RequestFriarBlessing && page != FriarsPageState.RitualComplete)
            {
                ShowFriars(page, "The selected action is unavailable.");
                return;
            }
            if (action is null)
            {
                ShowFriars(page);
                return;
            }

            var result = await DesktopCharacterActions.ExecuteAsync(session, action, token);
            page = await DesktopCharacterActions.ReadFriarsAsync(session, token);
            if (!ReferenceEquals(inventory, _inventory)) return;
            inventory.ApplyLiveSnapshot(DesktopLiveDataProvider.ProjectInventory(role, result.Inventory, _catalog));
            var effects = string.Join(", ", result.Status.Effects.Where(effect => effect.Turns > 0).Select(effect =>
                $"{effect.Name} ({effect.Turns})"));
            ShowFriars(page, result.RejectionReason ?? effects);
        });
    }

    private void ShowFriars(FriarsPageState page, string? detail = null)
    {
        if (this.FindControl<TextBlock>("FriarsPageStatus") is { } status)
        {
            var description = page switch
            {
                FriarsPageState.CollectingItems => "Collect the three ritual items.",
                FriarsPageState.ReadyForRitual => "The ritual is available.",
                FriarsPageState.RitualComplete => "Ritual complete. Blessings are available.",
                _ => "Friars state unavailable."
            };
            status.Text = string.IsNullOrWhiteSpace(detail) ? description : $"{description} {detail}";
        }
        if (this.FindControl<Button>("FriarRitualButton") is { } ritual)
            ritual.IsEnabled = page == FriarsPageState.ReadyForRitual;
        foreach (var name in new[] { "FriarFoodButton", "FriarFamiliarButton", "FriarBoozeButton" })
            if (this.FindControl<Button>(name) is { } blessing)
                blessing.IsEnabled = page == FriarsPageState.RitualComplete;
    }

    private CombineCharacterItems? _combinePreview;
    private string? _combinePreviewName;

    public async void PreviewCharacterAcquisitionClick(object? sender, RoutedEventArgs e)
    {
        var name = this.FindControl<TextBox>("CharacterAcquireItem")?.Text?.Trim();
        if (_catalog is null || string.IsNullOrWhiteSpace(name))
        {
            SetStatus("Enter the item name.");
            return;
        }

        var inventory = _inventory;
        var role = _selectedRole;
        _combinePreview = null;
        _combinePreviewName = null;
        if (this.FindControl<Button>("CharacterCombineButton") is { } start) start.IsEnabled = false;
        await RunBusyOperationAsync("Finding item sources", async token =>
        {
            var session = await _live.RequireSessionAsync(role, "find item sources", token);
            var inventoryNow = await session.Inventory.GetAsync(refresh: true, token);
            var storage = await DesktopCharacterActions.ReadStorageAsync(session, token);
            var mall = await _live.LoadCheapestMallPriceAsync(role, name, token);
            if (!ReferenceEquals(inventory, _inventory)) return;

            var lines = new List<string>();
            var target = _catalog.Items.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (target is not null)
            {
                var targetId = int.TryParse(target.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                var closetCount = storage.Closet.Count(targetId);
                var storageCount = storage.Storage.Count(targetId);
                lines.Add($"Closet {closetCount} · Storage {storageCount}");
            }
            if (mall is { } price) lines.Add($"Mall search from {price:N0} Meat");
            foreach (var coinmaster in CoinmasterItemSources.Entries.Where(entry =>
                string.Equals(entry.ItemName, name, StringComparison.OrdinalIgnoreCase)))
                lines.Add($"Coinmaster · {coinmaster.CurrencyCost} {coinmaster.Currency}"
                    + (coinmaster.RequiresTicket ? " · ticket required" : ""));

            foreach (var recipe in CharacterRecipeCatalog.Find(_catalog, name))
            {
                lines.Add($"{recipe.Method} · {string.Join(" + ", recipe.IngredientNames)}");
                if (recipe.CombineAction is not { } combine) continue;
                var haveIngredients = new[] { combine.FirstItemId, combine.SecondItemId }.GroupBy(id => id)
                    .All(group => inventoryNow.Count(group.Key) >= group.Count());
                lines.Add(haveIngredients ? "Ingredients in inventory · may need meat paste" : "Ingredients missing from inventory");
                if (haveIngredients && _combinePreview is null)
                {
                    _combinePreview = combine;
                    _combinePreviewName = name;
                }
            }
            if (this.FindControl<Button>("CharacterCombineButton") is { } button) button.IsEnabled = _combinePreview is not null;
            if (this.FindControl<TextBlock>("CharacterAcquisitionStatus") is { } status)
                status.Text = lines.Count == 0 ? "No sources found." : string.Join("\n", lines);
        });
    }

    public async void CombineCharacterItemClick(object? sender, RoutedEventArgs e)
    {
        var name = this.FindControl<TextBox>("CharacterAcquireItem")?.Text?.Trim();
        if (_combinePreview is not { } combine || !string.Equals(name, _combinePreviewName, StringComparison.Ordinal))
        {
            SetStatus("Find sources for the item before combining.");
            return;
        }
        await RunCharacterActionAsync(combine);
    }

    /// <summary>Moves one unit of the item to the closet, but only while that item is still the selected row.</summary>
    private Task MoveSelectedToClosetAsync(string itemId)
    {
        if (_inventory.SelectedItem?.ItemId != itemId || !int.TryParse(itemId, out var id) || id <= 0)
        {
            ReportInventoryResult("That item is no longer selected or shown; select it again.", error: true);
            return Task.CompletedTask;
        }
        return RunCharacterActionAsync(new MoveClosetItem(id, 1, IntoCloset: true));
    }

    public bool SupportsCloset => true;
    public bool SupportsInfo => true;

    public void MoveToCloset(ItemMenuTarget item)
        => _ = GuardedAsync($"Closet {item.Name}", () =>
        {
            _inventory.SelectedItem = _inventory.Items.FirstOrDefault(r => r.ItemId == item.ItemId);
            return MoveSelectedToClosetAsync(item.ItemId);
        });

    public void ShowInfo(ItemMenuTarget item)
    {
        var row = _inventory.Items.FirstOrDefault(r => r.ItemId == item.ItemId);
        if (row is null)
        {
            ReportInventoryResult($"{item.Name} is not in the loaded inventory; refresh and try again.", error: true);
            return;
        }
        _inventory.SelectedItem = row;
        ReportInventoryResult(InventoryActionPlanner.Describe(_inventory.Classify(row), row.Name, row.Quantity));
    }

    private void RenderInventoryActions(DesktopItemDetail detail)
    {
        if (_inventoryDetailPanel is null || !int.TryParse(detail.ItemId, out var id) || id <= 0)
            return;

        void AddButton(string label, Func<Task> execute, string style = "secondary")
        {
            var button = new Button
            {
                Content = label, Classes = { style }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center, MinHeight = 38, FontSize = 14
            };
            if (style == "primary") button.FontWeight = Avalonia.Media.FontWeight.SemiBold;
            button.Click += async (_, _) => await GuardedAsync(label, execute);
            _inventoryDetailPanel.Children.Add(button);
        }

        // Use/Eat/Drink/Chew and Equip come from the item classification and share one code path
        // with the context menu (overfill warning, gates, readable result).
        var row = _inventory.SelectedItem;
        if (row is null) return;
        var target = _inventory.ToMenuTarget(row);
        var quantityBox = _inventoryView?.FindControl<NumericUpDown>("InventoryQuantity");
        if (quantityBox is not null)
        {
            quantityBox.Maximum = Math.Max(1, row.Quantity);
            if (quantityBox.Value is null || quantityBox.Value > row.Quantity) quantityBox.Value = 1;
        }
        if (_inventoryView?.FindControl<StackPanel>("InventoryQuantityRow") is { } quantityRow)
            quantityRow.IsVisible = target.Use != ItemUseKind.None;
        int Quantity() => (int)Math.Clamp(quantityBox?.Value ?? 1, 1, Math.Max(1, row.Quantity));
        if (target.Use != ItemUseKind.None)
            AddButton(target.Use.ToString(), () => RunInventoryConsumeAsync(target, target.Use, Quantity()), "primary");
        var firstEquip = true;
        foreach (var slot in target.EquipSlots ?? Array.Empty<string>())
        {
            AddButton($"Equip · {slot}", () => RunInventoryEquipAsync(target, slot), firstEquip && target.Use == ItemUseKind.None ? "primary" : "secondary");
            firstEquip = false;
        }
        AddButton("Move one to closet", () => MoveSelectedToClosetAsync(detail.ItemId));
        var organ = _inventory.Classify(row);
        if (organ.Organ != ItemOrgan.None)
        {
            var cost = organ.OrganCost?.Size is { } size ? $"{size} per unit" : "cost unknown";
            _inventoryDetailPanel.Children.Add(new TextBlock
            {
                Text = $"{InventoryActionPlanner.Label(organ)}: {cost} · {_inventory.OrganSummary}",
                FontSize = 12, Classes = { "muted" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
        }
    }

    private void InitializeGearViewControls()
    {
        if (this.FindControl<ComboBox>("FamiliarPicker") is { } famPicker)
            famPicker.ItemsSource = _gear.FilteredFamiliars;
        if (this.FindControl<ComboBox>("FamiliarItemPicker") is { } famItemPicker)
            famItemPicker.ItemsSource = _gear.FilteredFamiliarItems;
        if (this.FindControl<ComboBox>("OutfitPicker") is { } outfitPicker)
            outfitPicker.ItemsSource = _gear.FilteredOutfits;
        if (this.FindControl<ComboBox>("MaximizerGoalPicker") is { } goalPicker)
        {
            goalPicker.ItemsSource = _gear.GoalChoices;
            goalPicker.SelectedItem = _gear.SelectedGoal;
        }
        if (this.FindControl<ItemsControl>("MaximizerChangesList") is { } changesList)
            changesList.ItemsSource = _gear.MaximizerChanges;
        SyncGearViewFromModel();
    }

    internal void SyncGearViewFromModel()
    {
        if (this.FindControl<ComboBox>("FamiliarPicker") is { } famPicker)
            famPicker.SelectedItem = _gear.SelectedFamiliar;
        if (this.FindControl<ComboBox>("FamiliarItemPicker") is { } famItemPicker)
            famItemPicker.SelectedItem = _gear.SelectedFamiliarItem;
        if (this.FindControl<ComboBox>("OutfitPicker") is { } outfitPicker)
            outfitPicker.SelectedItem = _gear.SelectedOutfit;
        if (this.FindControl<ComboBox>("MaximizerGoalPicker") is { } goalPicker)
            goalPicker.SelectedItem = _gear.SelectedGoal;
        if (this.FindControl<TextBlock>("MaximizerSummaryText") is { } summary)
            summary.Text = _gear.MaximizerSummary;
        if (this.FindControl<Border>("MaximizerChangesBorder") is { } border)
            border.IsVisible = _gear.MaximizerChanges.Count > 0;
        if (this.FindControl<Button>("EquipMaximizedButton") is { } equipBtn)
            equipBtn.IsEnabled = _gear.CanEquipMaximized;
    }

    public void SeedGearForQa(
        IReadOnlyList<EquipmentSlotRow> equipmentRows,
        IReadOnlyList<OwnedFamiliar> familiars,
        IReadOnlyList<AvailableOutfit> outfits,
        Inventory inventory,
        ModifierMaximizerResult maximizerResult)
    {
        if (this.FindControl<ItemsControl>("CharacterEquipmentStatus") is { } equipment)
            equipment.ItemsSource = equipmentRows;
        _gear.SetFamiliars(familiars);
        _gear.SetFamiliarItems(inventory, _catalog);
        _gear.SetOutfits(outfits);
        _gear.SelectedGoal = _gear.GoalChoices.FirstOrDefault(g => g.Goal == maximizerResult.Goal) ?? _gear.GoalChoices[0];
        _gear.ApplyMaximizerPreview(maximizerResult, familiars.FirstOrDefault(f => f.IsActive)?.FamiliarId);
        if (this.FindControl<TextBox>("CharacterFamiliarId") is { } famId && _gear.SelectedFamiliar is { } activeFam)
            famId.Text = activeFam.FamiliarId.ToString(CultureInfo.InvariantCulture);
        if (this.FindControl<TextBox>("CharacterOutfitId") is { } outfitId && _gear.SelectedOutfit is { } firstOutfit)
            outfitId.Text = firstOutfit.OutfitId.ToString(CultureInfo.InvariantCulture);
        SyncGearViewFromModel();
    }

    public void FamiliarSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _gear.FamiliarSearchText = (sender as TextBox)?.Text ?? string.Empty;
        SyncGearViewFromModel();
    }

    public void FamiliarItemSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _gear.FamiliarItemSearchText = (sender as TextBox)?.Text ?? string.Empty;
        SyncGearViewFromModel();
    }

    public void OutfitSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _gear.OutfitSearchText = (sender as TextBox)?.Text ?? string.Empty;
        SyncGearViewFromModel();
    }

    public void FamiliarSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if ((sender as ComboBox)?.SelectedItem is GearFamiliarOption selected)
        {
            _gear.SelectedFamiliar = selected;
            if (this.FindControl<TextBox>("CharacterFamiliarId") is { } box)
                box.Text = selected.FamiliarId.ToString(CultureInfo.InvariantCulture);
        }
    }

    public void OutfitSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if ((sender as ComboBox)?.SelectedItem is GearOutfitOption selected)
        {
            _gear.SelectedOutfit = selected;
            if (this.FindControl<TextBox>("CharacterOutfitId") is { } box)
                box.Text = selected.OutfitId.ToString(CultureInfo.InvariantCulture);
        }
    }

    public void MaximizerGoalSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if ((sender as ComboBox)?.SelectedItem is MaximizerGoalOption goal)
        {
            _gear.SelectedGoal = goal;
            SyncGearViewFromModel();
        }
    }

    public async void MaximizeLoadoutPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (_catalog is null)
        {
            SetStatus("KoLmafia catalog data is unavailable.");
            return;
        }
        var goal = (this.FindControl<ComboBox>("MaximizerGoalPicker")?.SelectedItem as MaximizerGoalOption)?.Goal
            ?? _gear.SelectedGoal.Goal;
        var inventory = _inventory;
        var role = _selectedRole;
        await RunBusyOperationAsync("Maximizing loadout", async token =>
        {
            var session = await _live.RequireSessionAsync(role, "maximize equipment", token);
            var snapshot = await DesktopCharacterActions.ReadAsync(session, token);
            if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole || _gear.SelectedGoal.Goal != goal) return;

            RenderCharacterEquipment(snapshot);
            _gear.SetFamiliarItems(snapshot.Inventory, _catalog);
            var result = _gear.PreviewMaximize(_catalog, snapshot.Status, snapshot.Equipment, snapshot.Inventory, goal);
            SyncGearViewFromModel();
            if (this.FindControl<TextBlock>("CharacterGearPreview") is { } preview)
                preview.Text = string.Empty;
            SetStatus(_gear.MaximizerSummary);
        });
    }

    public async void EquipMaximizedLoadoutClick(object? sender, RoutedEventArgs e)
    {
        var plannedResult = _gear.LastMaximizerResult;
        if (!_gear.CanEquipMaximized || plannedResult is null)
        {
            SetStatus("Run Maximize preview first.");
            return;
        }
        var inventory = _inventory;
        var role = _selectedRole;
        await RunBusyOperationAsync("Equipping maximized loadout", async token =>
        {
            var session = await _live.RequireSessionAsync(role, "equip maximized loadout", token);
            if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;

            // Verify starting slots and active familiar still match the preview before sending any equip POST.
            var baseline = await DesktopCharacterActions.ReadAsync(session, token);
            if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;
            if (!ReferenceEquals(plannedResult, _gear.LastMaximizerResult)
                || plannedResult.Goal != _gear.SelectedGoal.Goal
                || !_gear.MatchesPreviewBaseline(baseline.Status, baseline.Equipment))
            {
                const string staleMessage = "Equipment or active familiar changed since preview. Run Maximize preview again.";
                RenderCharacterEquipment(baseline);
                _gear.SetFamiliarItems(baseline.Inventory, _catalog);
                _gear.InvalidateMaximizerPreview(staleMessage);
                SyncGearViewFromModel();
                if (this.FindControl<TextBlock>("CharacterGearPreview") is { } stalePreview)
                    stalePreview.Text = staleMessage;
                SetStatus(staleMessage);
                return;
            }

            MaximizerExecutionReport? report = null;
            string? unexpectedError = null;
            try
            {
                report = await _gear.ExecuteMaximizedLoadoutAsync((step, ct) =>
                    step.Kind == MaximizerStepKind.Unequip
                        ? session.Character.UnequipAsync(step.Slot, ct)
                        : session.Character.EquipAsync(step.Item!.Value, step.Slot, ct), token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                unexpectedError = $"Equip maximized loadout failed: {ex.Message}";
                _gear.InvalidateMaximizerPreview(unexpectedError);
            }
            finally
            {
                if (ReferenceEquals(inventory, _inventory) && role == _selectedRole)
                {
                    try
                    {
                        var snapshot = await DesktopCharacterActions.ReadAsync(session, token);
                        if (ReferenceEquals(inventory, _inventory) && role == _selectedRole)
                        {
                            RenderCharacterEquipment(snapshot);
                            _gear.SetFamiliarItems(snapshot.Inventory, _catalog);
                            if (unexpectedError is null && report?.FinalStatus == ActionStatus.Done && _catalog is not null)
                                _gear.PreviewMaximize(_catalog, snapshot.Status, snapshot.Equipment, snapshot.Inventory, _gear.SelectedGoal.Goal);
                            else
                                _gear.InvalidateMaximizerPreview(unexpectedError ?? report?.Summary);
                            inventory.ApplyLiveSnapshot(DesktopLiveDataProvider.ProjectInventory(role, snapshot.Inventory, _catalog));
                        }
                    }
                    catch (Exception)
                    {
                        _gear.InvalidateMaximizerPreview(unexpectedError ?? report?.Summary);
                    }

                    if (ReferenceEquals(inventory, _inventory) && role == _selectedRole)
                    {
                        SyncGearViewFromModel();
                        var message = unexpectedError ?? report?.Summary ?? "Equipment refreshed.";
                        if (this.FindControl<TextBlock>("CharacterGearPreview") is { } preview)
                            preview.Text = message;
                        SetStatus(message);
                    }
                }
            }
        }, forceSidebarRefresh: true);
    }

    public async void ReadCharacterEquipmentClick(object? sender, RoutedEventArgs e)
        => await RunCharacterActionAsync(null);

    public async void ReadCharacterStorageClick(object? sender, RoutedEventArgs e)
    {
        var role = _selectedRole;
        var inventory = _inventory;
        await RunBusyOperationAsync("Reading closet and storage", async token =>
        {
            var session = await _live.RequireSessionAsync(role, "read closet and storage", token);
            var snapshot = await DesktopCharacterActions.ReadStorageAsync(session, token);
            if (ReferenceEquals(inventory, _inventory)) ShowCharacterStorage(snapshot, role);
        });
    }

    public async void TakeCharacterStoredItemClick(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<ComboBox>("CharacterStoredItem")?.SelectedItem is not CharacterStoredItemRow item)
        {
            SetStatus("Select an item in your closet or storage.");
            return;
        }

        await RunCharacterActionAsync(item.InCloset
            ? new MoveClosetItem(item.ItemId, 1, IntoCloset: false)
            : new PullStorageItem(item.ItemId, 1));
    }

    private void ShowCharacterStorage(CharacterStorageSnapshot snapshot, AccountRole role)
    {
        if (this.FindControl<ComboBox>("CharacterStoredItem") is { } picker)
        {
            var closet = DesktopLiveDataProvider.ProjectInventory(role, snapshot.Closet, _catalog).Items;
            var storage = DesktopLiveDataProvider.ProjectInventory(role, snapshot.Storage, _catalog).Items;
            picker.ItemsSource = closet.Select(item => (Item: item, InCloset: true))
                .Concat(storage.Select(item => (Item: item, InCloset: false)))
                .Where(row => int.TryParse(row.Item.ItemId, out _))
                .Select(row => new CharacterStoredItemRow(int.Parse(row.Item.ItemId, CultureInfo.InvariantCulture),
                    row.InCloset, $"{(row.InCloset ? "Closet" : "Storage")} · {row.Item.Name} ({row.Item.Quantity})"))
                .ToArray();
        }
        if (this.FindControl<TextBlock>("CharacterStorageStatus") is { } status)
            status.Text = snapshot.Status.StoragePullsRemaining switch
            {
                < 0 => "Storage pulls unlimited",
                { } remaining => $"Storage pulls remaining: {remaining}",
                _ => "Storage pull limit unavailable"
            };
    }

    public async void RestCharacterClick(object? sender, RoutedEventArgs e)
        => await RunCharacterActionAsync(new RestAtCampground());

    public async void ApplyCharacterMoodClick(object? sender, RoutedEventArgs e)
    {
        var name = this.FindControl<TextBox>("CharacterMoodEffect")?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name) || !TryReadSkillId(out var id)
            || _catalog?.Skills.FirstOrDefault(skill => skill.Id == id) is not { } skill)
        {
            SetStatus("Enter an effect name and the skill (name or ID).");
            return;
        }

        var inventory = _inventory;
        var role = _selectedRole;
        await RunBusyOperationAsync("Checking mood", async token =>
        {
            var session = await _live.RequireSessionAsync(role, "renew an effect", token);
            if (!ReferenceEquals(inventory, _inventory)) return;
            var result = await DesktopCharacterActions.EnsureEffectAsync(session, new CharacterMoodRule(name, id, skill.MpCost), token);
            if (!ReferenceEquals(inventory, _inventory)) return;
            inventory.ApplyLiveSnapshot(DesktopLiveDataProvider.ProjectInventory(role, result.Snapshot.Inventory, _catalog));
            SetStatus(result.Message);
        }, forceSidebarRefresh: true);
    }

    public async void CastCharacterSkillClick(object? sender, RoutedEventArgs e)
    {
        if (TryReadSkillId(out var id) && id > 0)
            await RunCharacterActionAsync(new CastCharacterSkill(id));
        else
            SetStatus("Enter a skill name or ID.");
    }

    public async void UnequipCharacterSlotClick(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<ComboBox>("CharacterSlotPicker")?.SelectedItem is EquipSlot slot)
            await RunCharacterActionAsync(new UnequipInventoryItem(slot));
        else
            SetStatus("Select an equipment slot.");
    }

    public async void WearCharacterOutfitClick(object? sender, RoutedEventArgs e)
    {
        var pickerId = (this.FindControl<ComboBox>("OutfitPicker")?.SelectedItem as GearOutfitOption)?.OutfitId;
        var manualText = this.FindControl<TextBox>("CharacterOutfitId")?.Text;
        if (GearViewModel.TryResolveManualOrPickerId(manualText, pickerId, allowNegative: true, "outfit", out var outfitId, out var error))
            await RunCharacterActionAsync(new WearCharacterOutfit(outfitId));
        else
            SetStatus(error!);
    }

    public async void SaveCharacterOutfitClick(object? sender, RoutedEventArgs e)
    {
        var name = this.FindControl<TextBox>("SaveOutfitNameBox")?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatus("Enter a name for the custom outfit.");
            return;
        }
        var role = _selectedRole;
        var inventory = _inventory;
        await RunBusyOperationAsync("Saving custom outfit", async token =>
        {
            var session = await _live.RequireSessionAsync(role, "save a custom outfit", token);
            if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;
            var outcome = await session.Character.SaveOutfitAsync(name, token);
            var outfits = await session.Character.GetOutfitsAsync(token);
            if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;
            _gear.SetOutfits(outfits);
            SyncGearViewFromModel();
            if (outcome.Status == ActionStatus.Done && this.FindControl<TextBox>("SaveOutfitNameBox") is { } box)
                box.Text = string.Empty;
            var message = outcome.Status == ActionStatus.Done
                ? $"Saved custom outfit \"{name}\"."
                : outcome.Rejection ?? $"Saving outfit \"{name}\" returned {outcome.Status}.";
            if (this.FindControl<TextBlock>("CharacterGearPreview") is { } preview)
                preview.Text = message;
            SetStatus(message);
        });
    }

    public async void SwitchCharacterFamiliarClick(object? sender, RoutedEventArgs e)
    {
        var pickerId = (this.FindControl<ComboBox>("FamiliarPicker")?.SelectedItem as GearFamiliarOption)?.FamiliarId;
        var manualText = this.FindControl<TextBox>("CharacterFamiliarId")?.Text;
        if (GearViewModel.TryResolveManualOrPickerId(manualText, pickerId, allowNegative: false, "familiar", out var familiarId, out var error))
            await RunCharacterActionAsync(new SelectCharacterFamiliar(familiarId));
        else
            SetStatus(error!);
    }

    public async void EquipCharacterFamiliarItemClick(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<ComboBox>("FamiliarItemPicker")?.SelectedItem is not GearItemOption item)
        {
            SetStatus("Select a familiar item from your inventory.");
            return;
        }
        await RunFamiliarEquipmentAsync(item.ItemId);
    }

    public async void UnequipCharacterFamiliarClick(object? sender, RoutedEventArgs e)
        => await RunFamiliarEquipmentAsync(null);

    private Task RunFamiliarEquipmentAsync(int? itemId)
    {
        var pickerId = (this.FindControl<ComboBox>("FamiliarPicker")?.SelectedItem as GearFamiliarOption)?.FamiliarId;
        var manualText = this.FindControl<TextBox>("CharacterFamiliarId")?.Text;
        if (GearViewModel.TryResolveManualOrPickerId(manualText, pickerId, allowNegative: false, "familiar", out var id, out var error))
            return RunCharacterActionAsync(new EquipCharacterFamiliar(id, itemId));
        SetStatus(error!);
        return Task.CompletedTask;
    }

    private bool TryReadCharacterId(string name, out int id)
        => int.TryParse(this.FindControl<TextBox>(name)?.Text, CultureInfo.InvariantCulture, out id);

    private void ClearCharacterEquipment()
    {
        ShowFriars(FriarsPageState.Unknown);
        if (this.FindControl<TextBlock>("CharacterGearPreview") is { } gear) gear.Text = string.Empty;
        _combinePreview = null;
        _combinePreviewName = null;
        if (this.FindControl<Button>("CharacterCombineButton") is { } combine) combine.IsEnabled = false;
        if (this.FindControl<TextBlock>("CharacterAcquisitionStatus") is { } acquisition)
            acquisition.Text = string.Empty;
        if (this.FindControl<ItemsControl>("CharacterEquipmentStatus") is { } equipment)
            equipment.ItemsSource = null;
        if (this.FindControl<TextBlock>("CharacterResourceStatus") is { } resources)
            resources.Text = string.Empty;
        if (this.FindControl<TextBlock>("CharacterStorageStatus") is { } storage)
            storage.Text = string.Empty;
        if (this.FindControl<ComboBox>("CharacterStoredItem") is { } storedItem)
            storedItem.ItemsSource = null;
        if (this.FindControl<TextBox>("CharacterFamiliarId") is { } familiar)
            familiar.Text = string.Empty;
        if (this.FindControl<TextBox>("CharacterOutfitId") is { } outfit)
            outfit.Text = string.Empty;
        if (this.FindControl<TextBox>("SaveOutfitNameBox") is { } saveName)
            saveName.Text = string.Empty;
        _gear.Clear();
        SyncGearViewFromModel();
    }

    private void RenderCharacterEquipment(CharacterSnapshot snapshot)
    {
        if (this.FindControl<ItemsControl>("CharacterEquipmentStatus") is { } equipment)
        {
            var rows = CharacterSlotChoices.Append(EquipSlot.Familiar).Select(slot => new EquipmentSlotRow(
                EquipmentLabel(slot), ItemNameOrId(snapshot.Equipment.Slots.GetValueOrDefault(slot)?.Id)));
            equipment.ItemsSource = rows.Append(new EquipmentSlotRow("Familiar",
                snapshot.Status.FamiliarName ?? FamiliarNameOrId(snapshot.Status.FamiliarId))).ToArray();
        }
    }

    /// <summary>The slots the Gear page's slot picker offers (0.4 order; the familiar has its own buttons).</summary>
    internal static IReadOnlyList<EquipSlot> CharacterSlotChoices { get; } =
    [
        EquipSlot.Hat, EquipSlot.Weapon, EquipSlot.OffHand, EquipSlot.Back, EquipSlot.Shirt, EquipSlot.Pants,
        EquipSlot.Accessory1, EquipSlot.Accessory2, EquipSlot.Accessory3
    ];

    private Task RunCharacterActionAsync(CharacterCommand? action)
    {
        var role = _selectedRole;
        var inventory = _inventory;
        return RunBusyOperationAsync(action is null ? "Reading equipment" : "Updating character", async token =>
        {
            var session = await _live.RequireSessionAsync(role, action is null ? "read the equipment" : "change the character", token);
            if (!ReferenceEquals(inventory, _inventory)) return;
            // Cast and rest go through the library's verified actions (confirmation by observed MP/HP/adventure change).
            string? verifiedMessage = null;
            CharacterSnapshot snapshot;
            if (action is CastCharacterSkill cast)
            {
                var outcome = await session.Character.CastAsync(cast.SkillId, 1, token);
                snapshot = await DesktopCharacterActions.ReadAsync(session, token);
                verifiedMessage = DescribeVerifiedCast(cast.SkillId, outcome);
            }
            else if (action is RestAtCampground)
            {
                var outcome = await session.Character.RestAsync(1, token);
                snapshot = await DesktopCharacterActions.ReadAsync(session, token);
                verifiedMessage = DescribeVerifiedRest(outcome, outcome.Before, outcome.After ?? snapshot.Status);
            }
            else
                snapshot = action is null
                    ? await DesktopCharacterActions.ReadAsync(session, token)
                    : await DesktopCharacterActions.ExecuteAsync(session, action, token);
            if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;

            RenderCharacterEquipment(snapshot);
            _gear.SetFamiliarItems(snapshot.Inventory, _catalog);
            if (_gear.LastMaximizerResult is not null
                && (action is SelectCharacterFamiliar or EquipCharacterFamiliar or WearCharacterOutfit or UnequipInventoryItem
                    || !_gear.MatchesPreviewBaseline(snapshot.Status, snapshot.Equipment)))
            {
                _gear.InvalidateMaximizerPreview("Loadout or active familiar changed — run Maximize preview again.");
            }
            if (action is null or SelectCharacterFamiliar or EquipCharacterFamiliar or WearCharacterOutfit or UnequipInventoryItem)
            {
                try
                {
                    var familiars = await session.Character.GetFamiliarsAsync(token);
                    var outfits = await session.Character.GetOutfitsAsync(token);
                    if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;
                    _gear.SetFamiliars(familiars);
                    _gear.SetOutfits(outfits);
                }
                catch (KolibriException) { }
            }
            if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;
            SyncGearViewFromModel();
            if (this.FindControl<TextBlock>("CharacterResourceStatus") is { } resources)
            {
                var observed = snapshot.Status;
                var counters = $"Fullness {observed.Fullness.Current} · Drunkenness {observed.Inebriety.Current} · Spleen {observed.Spleen.Current}";
                var pool = $"HP {observed.Hp}/{observed.MaxHp} · MP {observed.Mp}/{observed.MaxMp} · {observed.Adventures} adventures";
                var effects = string.Join(", ", observed.Effects.Where(effect => effect.Turns > 0).Select(effect => $"{effect.Name} ({effect.Turns})"));
                resources.Text = string.Join("\n", new[] { pool, counters, effects }.Where(line => line.Length > 0));
                if (_catalog is not null)
                {
                    var modifiers = CharacterModifierCalculator.Calculate(_catalog, observed, snapshot.Equipment);
                    if (modifiers.Values.Count > 0)
                        resources.Text += "\nCatalog modifiers: " + string.Join(", ",
                            modifiers.Values.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value:+0.##;-0.##;0}"));
                    if (modifiers.Unresolved.Count > 0)
                        resources.Text += $"\n{modifiers.Unresolved.Count} modifiers or sources need more data.";
                }
            }

            if (this.FindControl<TextBox>("CharacterFamiliarId") is { } familiar)
            {
                // Keep ID field 1:1 with the picker selection; never overwrite an intentionally chosen picker familiar with the active familiar.
                if (_gear.SelectedFamiliar is { } chosenFamiliar)
                    familiar.Text = chosenFamiliar.FamiliarId.ToString(CultureInfo.InvariantCulture);
                else if (string.IsNullOrWhiteSpace(familiar.Text))
                    familiar.Text = snapshot.Status.FamiliarId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            }
            var observedInventory = DesktopLiveDataProvider.ProjectInventory(role, snapshot.Inventory, _catalog);
            inventory.ApplyLiveSnapshot(observedInventory);
            if (action is MoveClosetItem or PullStorageItem)
            {
                var storage = await DesktopCharacterActions.ReadStorageAsync(session, token);
                if (!ReferenceEquals(inventory, _inventory) || role != _selectedRole) return;
                ShowCharacterStorage(storage, role);
            }
            if (ReferenceEquals(inventory, _inventory) && role == _selectedRole)
                SetStatus(verifiedMessage ?? snapshot.RejectionReason ?? DescribeCharacterAction(action, snapshot));
        }, forceSidebarRefresh: action is CastCharacterSkill or RestAtCampground or WearCharacterOutfit or SelectCharacterFamiliar or EquipCharacterFamiliar or UnequipInventoryItem);
    }

    private static string EquipmentLabel(EquipSlot slot) => slot switch
    {
        EquipSlot.Accessory1 => "Accessory 1",
        EquipSlot.Accessory2 => "Accessory 2",
        EquipSlot.Accessory3 => "Accessory 3",
        EquipSlot.Familiar => "Familiar equipment",
        _ => InventoryActionPlanner.SlotLabel(slot)
    };

    /// <summary>The 0.4 text of one cast: confirmed or not, and the adventures it used (unknown without both statuses).</summary>
    internal static string DescribeVerifiedCast(int skillId, ActionResult outcome)
    {
        var spent = outcome.Before is not { } before || outcome.After is not { } after
            ? "adventures used: unknown"
            : $"adventures used: {Math.Max(0, before.Adventures - after.Adventures)}";
        return outcome.Status == ActionStatus.Done
            ? $"Cast of skill {skillId} confirmed ({spent})."
            : $"Cast of skill {skillId} not confirmed: {outcome.Rejection ?? "no observed change"} ({spent}).";
    }

    /// <summary>The 0.4 text of one rest. <paramref name="before"/>/<paramref name="after"/> are the statuses around it.</summary>
    internal static string DescribeVerifiedRest(ActionResult outcome, Status? before, Status? after)
    {
        var adv = before is null || after is null ? "adventures used: unknown" : $"adventures used: {Math.Max(0, before.Adventures - after.Adventures)}";
        if (outcome.Completed == 1 && outcome.Status == ActionStatus.Done && after is not null)
            return $"Rest confirmed: HP {after.Hp}/{after.MaxHp}, MP {after.Mp}/{after.MaxMp} ({adv}).";
        var unclear = outcome.Status == ActionStatus.Unclear;
        return $"Rest not confirmed: {outcome.Rejection ?? "no observed change"} ({adv}).{(unclear ? " Check the account before resting again." : "")}";
    }

    private static string DescribeCharacterAction(CharacterCommand? action, CharacterSnapshot snapshot)
    {
        if (action is null) return "Equipment loaded.";
        var status = snapshot.Status;
        var confirmed = action switch
        {
            UnequipInventoryItem unequip => DesktopCharacterActions.Worn(snapshot.Equipment, unequip.Slot) is 0,
            SelectCharacterFamiliar familiar => status.FamiliarId == familiar.FamiliarId,
            EquipCharacterFamiliar gear when status.FamiliarId == gear.FamiliarId
                => (DesktopCharacterActions.Worn(snapshot.Equipment, EquipSlot.Familiar) ?? 0) == (gear.ItemId ?? 0),
            _ => (bool?)null
        };
        return confirmed switch
        {
            true => "Character change confirmed.",
            false => "KoL did not confirm the requested change. Character state refreshed.",
            null => "Character state refreshed."
        };
    }
}
