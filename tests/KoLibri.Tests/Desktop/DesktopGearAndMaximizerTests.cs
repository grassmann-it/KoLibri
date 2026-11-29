using KoLibri.Desktop;
using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests.Desktop;

public sealed class DesktopGearAndMaximizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static KoLmafiaCatalog BuildCatalog() => new(
        Monsters: Array.Empty<MafiaMonsterRecord>(),
        Items:
        [
            new MafiaItemRecord { Id = "2624", Name = "bat hat", PrimaryUse = ["hat"] },
            new MafiaItemRecord { Id = "201", Name = "short dagger", PrimaryUse = ["weapon"] },
            new MafiaItemRecord { Id = "202", Name = "lucky shield", PrimaryUse = ["offhand"] },
            new MafiaItemRecord { Id = "203", Name = "giant halberd", PrimaryUse = ["weapon"] },
            new MafiaItemRecord { Id = "9345", Name = "amulet coin", PrimaryUse = ["familiar"] },
            new MafiaItemRecord { Id = "471", Name = "hot wing", PrimaryUse = ["food"] }
        ],
        Skills: Array.Empty<MafiaSkillRecord>(),
        Adventures: Array.Empty<MafiaAdventureRecord>(),
        Zones: Array.Empty<MafiaZoneRecord>(),
        Effects: Array.Empty<MafiaEffectRecord>(),
        Modifiers:
        [
            new MafiaModifierRecord { Header = "Item", Description = "bat hat", Extras = ["Item Drop: +15"] },
            new MafiaModifierRecord { Header = "Item", Description = "short dagger", Extras = ["Item Drop: +5"] },
            new MafiaModifierRecord { Header = "Item", Description = "lucky shield", Extras = ["Item Drop: +5"] },
            new MafiaModifierRecord { Header = "Item", Description = "giant halberd", Extras = ["Item Drop: +30"] },
            new MafiaModifierRecord { Header = "Item", Description = "amulet coin", Extras = ["Meat Drop: +50, Generic"] }
        ],
        Concoctions: Array.Empty<MafiaConcoctionRecord>(),
        MonsterParts: Array.Empty<MafiaMonsterPartRecord>(),
        Restores: Array.Empty<MafiaRestoreRecord>(),
        LoadedAt: Now,
        SourcePath: "test")
    {
        Equipment =
        [
            new MafiaEquipmentRecord { ItemId = "201", Name = "short dagger", WeaponType = "1-handed knife" },
            new MafiaEquipmentRecord { ItemId = "202", Name = "lucky shield", WeaponType = "shield: 5" },
            new MafiaEquipmentRecord { ItemId = "203", Name = "giant halberd", WeaponType = "2-handed polearm" }
        ]
    };

    [Fact]
    public void Searchable_familiar_familiar_item_and_outfit_pickers_filter_accurately()
    {
        var vm = new GearViewModel();
        vm.SetFamiliars(
        [
            new OwnedFamiliar(15, "Baby Gravy Fairy", "Sparkles", 20, 9345, "amulet coin", IsActive: true),
            new OwnedFamiliar(2, "Leprechaun", "Lucky", 18, 849, "Meat detector", IsActive: false),
            new OwnedFamiliar(12, "Blood-Faced Volleyball", "Spike", 15, null, null, IsActive: false)
        ]);
        vm.SetFamiliarItems(
            new Inventory([new InventoryItem(9345, "amulet coin", 1), new InventoryItem(471, "hot wing", 5)], Now),
            BuildCatalog());
        vm.SetOutfits(
        [
            new AvailableOutfit(-1, "Item Farm", IsCustom: true),
            new AvailableOutfit(-2, "Rollover", IsCustom: true),
            new AvailableOutfit(9, "Swashbuckling Getup", IsCustom: false)
        ]);

        // Active familiar selected by default
        Assert.Equal(3, vm.FilteredFamiliars.Count);
        Assert.Equal(15, vm.SelectedFamiliar?.FamiliarId);
        Assert.Contains("Sparkles · Baby Gravy Fairy (#15) · 20 lb", vm.SelectedFamiliar!.DisplayText);

        // Search familiar by species or equipped item
        vm.FamiliarSearchText = "leprechaun";
        Assert.Single(vm.FilteredFamiliars);
        Assert.Equal(2, vm.SelectedFamiliar?.FamiliarId);

        vm.FamiliarSearchText = "amulet";
        Assert.Single(vm.FilteredFamiliars);
        Assert.Equal(15, vm.SelectedFamiliar?.FamiliarId);

        // Familiar items exclude non-familiar inventory items (hot wing)
        Assert.Single(vm.FilteredFamiliarItems);
        Assert.Equal(9345, vm.FilteredFamiliarItems[0].ItemId);

        // Search outfits by name and kind ("custom" vs "standard")
        Assert.Equal(3, vm.FilteredOutfits.Count);
        vm.OutfitSearchText = "custom";
        Assert.Equal(2, vm.FilteredOutfits.Count);
        Assert.All(vm.FilteredOutfits, o => Assert.True(o.IsCustom));
        vm.OutfitSearchText = "swash";
        Assert.Single(vm.FilteredOutfits);
        Assert.Equal(9, vm.SelectedOutfit?.OutfitId);
        Assert.Contains("Standard", vm.SelectedOutfit!.DisplayText);
    }

    [Fact]
    public async Task Maximizer_preview_builds_delta_table_and_one_click_equip_runs_ordered_steps_and_stops_on_error()
    {
        var catalog = BuildCatalog();
        var status = new Status("Tester", 13, 5000, 40, Now) { FamiliarId = 15 };
        var equipment = new Equipment(new Dictionary<EquipSlot, ItemRef?>
        {
            [EquipSlot.Weapon] = 201,
            [EquipSlot.OffHand] = 202
        }, Now);
        var inventory = new Inventory(
        [
            new InventoryItem(2624, "bat hat", 1),
            new InventoryItem(203, "giant halberd", 1)
        ], Now);

        var vm = new GearViewModel();
        Assert.False(vm.CanEquipMaximized);

        var preview = vm.PreviewMaximize(catalog, status, equipment, inventory, ModifierGoal.ItemDrop);

        Assert.True(vm.CanEquipMaximized);
        Assert.Equal(35m, preview.TotalDelta); // Hat (+15) + 2H Weapon (+30) - 1H (+5) - OffHand (+5) = +35
        Assert.Equal(3, vm.MaximizerChanges.Count);
        Assert.Contains("10 → 45 (+35)", vm.MaximizerSummary);

        // Full 1-click sequential execution: Unequip OffHand MUST precede Equip Weapon
        var executed = new List<MaximizerStep>();
        var okReport = await vm.ExecuteMaximizedLoadoutAsync((step, _) =>
        {
            executed.Add(step);
            return Task.FromResult(new ActionResult(ActionStatus.Done, 1, null, null));
        });

        Assert.Equal(ActionStatus.Done, okReport.FinalStatus);
        Assert.Equal(3, okReport.CompletedSteps);
        Assert.Equal(MaximizerStepKind.Unequip, executed[0].Kind);
        Assert.Equal(EquipSlot.OffHand, executed[0].Slot);
        Assert.Contains(executed, s => s.Kind == MaximizerStepKind.Equip && s.Slot == EquipSlot.Weapon && s.Item == new ItemRef(203));
        Assert.True(executed.FindIndex(s => s.Slot == EquipSlot.OffHand) < executed.FindIndex(s => s.Slot == EquipSlot.Weapon));

        // Stop immediately on Rejected or Unclear without running remaining steps!
        var partialCalls = 0;
        var stoppedReport = await vm.ExecuteMaximizedLoadoutAsync((_, _) =>
        {
            partialCalls++;
            return Task.FromResult(partialCalls == 2
                ? new ActionResult(ActionStatus.Unclear, 0, "Connection lost after POST.", null)
                : new ActionResult(ActionStatus.Done, 1, null, null));
        });

        Assert.Equal(ActionStatus.Unclear, stoppedReport.FinalStatus);
        Assert.Equal(1, stoppedReport.CompletedSteps);
        Assert.Equal(2, partialCalls);
        Assert.Contains("Stopped after 1/3", stoppedReport.Summary);
    }

    [Fact]
    public async Task Outfit_wear_custom_and_save_roundtrip_via_session_character_actions()
    {
        var kol = new FakeKol()
            .On("POST inv_equip.php", "<html><body>You put on an outfit.</body></html>")
            .On("POST inv_equip.php", "<html><body>Your custom outfit has been saved.</body></html>");
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var wear = await session.Character.WearOutfitAsync(-2);
        Assert.Equal(ActionStatus.Done, wear.Status);
        Assert.Contains(kol.Requests, r => r.Method == "POST" && r.Form.Contains("whichoutfit=-2"));

        var save = await session.Character.SaveOutfitAsync("Rollover Max");
        Assert.Equal(ActionStatus.Done, save.Status);
        Assert.Contains(kol.Requests, r => r.Method == "POST" && r.Form.Contains("action=customoutfit") && r.Form.Contains("outfitname=Rollover+Max"));
    }

    [Fact]
    public async Task Stale_preview_invalidates_on_goal_or_familiar_change_and_mid_sequence_exception_is_caught()
    {
        var catalog = BuildCatalog();
        var status = new Status("Tester", 13, 5000, 40, Now) { FamiliarId = 15 };
        var equipment = new Equipment(new Dictionary<EquipSlot, ItemRef?>
        {
            [EquipSlot.Weapon] = 201,
            [EquipSlot.OffHand] = 202
        }, Now);
        var inventory = new Inventory(
        [
            new InventoryItem(2624, "bat hat", 1),
            new InventoryItem(203, "giant halberd", 1)
        ], Now);

        var vm = new GearViewModel();
        vm.PreviewMaximize(catalog, status, equipment, inventory, ModifierGoal.ItemDrop);
        Assert.True(vm.CanEquipMaximized);
        Assert.True(vm.MatchesPreviewBaseline(status, equipment));

        // Equipment or familiar drift invalidates baseline check.
        Assert.False(vm.MatchesPreviewBaseline(status with { FamiliarId = 2 }, equipment));
        var driftedEquip = new Equipment(new Dictionary<EquipSlot, ItemRef?> { [EquipSlot.Weapon] = 201, [EquipSlot.OffHand] = null }, Now);
        Assert.False(vm.MatchesPreviewBaseline(status, driftedEquip));

        // Changing SelectedGoal immediately clears preview.
        vm.SelectedGoal = vm.GoalChoices.First(g => g.Goal == ModifierGoal.MeatDrop);
        Assert.False(vm.CanEquipMaximized);
        Assert.Null(vm.LastMaximizerResult);
        Assert.Empty(vm.MaximizerChanges);

        // Changing active familiar via SetFamiliars immediately clears preview.
        vm.PreviewMaximize(catalog, status, equipment, inventory, ModifierGoal.ItemDrop);
        Assert.True(vm.CanEquipMaximized);
        vm.SetFamiliars([new OwnedFamiliar(2, "Leprechaun", "Lucky", 18, null, null, IsActive: true)]);
        Assert.False(vm.CanEquipMaximized);
        Assert.Null(vm.LastMaximizerResult);

        // Exception mid-sequence is caught per step, reports partial completion, and invalidates preview.
        vm.PreviewMaximize(catalog, status, equipment, inventory, ModifierGoal.ItemDrop);
        var calls = 0;
        var exReport = await vm.ExecuteMaximizedLoadoutAsync((_, _) =>
        {
            calls++;
            if (calls == 2) throw new InvalidOperationException("boom mid-equip");
            return Task.FromResult(new ActionResult(ActionStatus.Done, 1, null, null));
        });
        Assert.Equal(ActionStatus.Unclear, exReport.FinalStatus);
        Assert.Equal(1, exReport.CompletedSteps);
        Assert.Equal(2, exReport.StepResults.Count);
        Assert.Contains("boom mid-equip", exReport.Summary);
        Assert.False(vm.CanEquipMaximized);
        Assert.Null(vm.LastMaximizerResult);
    }

    [Fact]
    public void Manual_id_textbox_rejects_invalid_input_instead_of_silently_using_picker()
    {
        // Invalid manual IDs MUST be rejected even when picker has a valid selection.
        Assert.False(GearViewModel.TryResolveManualOrPickerId("0", pickerId: 15, allowNegative: false, "familiar", out _, out var errZero));
        Assert.Contains("Invalid familiar ID", errZero);

        Assert.False(GearViewModel.TryResolveManualOrPickerId("abc", pickerId: 15, allowNegative: false, "familiar", out _, out var errAlpha));
        Assert.Contains("Invalid familiar ID", errAlpha);

        Assert.False(GearViewModel.TryResolveManualOrPickerId("-3", pickerId: 15, allowNegative: false, "familiar", out _, out var errNeg));
        Assert.Contains("Invalid familiar ID", errNeg);

        Assert.False(GearViewModel.TryResolveManualOrPickerId("0", pickerId: -1, allowNegative: true, "outfit", out _, out var errOutfitZero));
        Assert.Contains("Invalid outfit ID", errOutfitZero);

        // Valid negative manual outfit ID is accepted.
        Assert.True(GearViewModel.TryResolveManualOrPickerId("-7", pickerId: 9, allowNegative: true, "outfit", out var outfitId, out var okErr));
        Assert.Equal(-7, outfitId);
        Assert.Null(okErr);

        // Empty manual textbox uses picker selection cleanly.
        Assert.True(GearViewModel.TryResolveManualOrPickerId("   ", pickerId: 2, allowNegative: false, "familiar", out var famId, out var pickerErr));
        Assert.Equal(2, famId);
        Assert.Null(pickerErr);
    }
}
