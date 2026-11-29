using KoLibri.Desktop;
using Xunit;

namespace KoLibri.Tests.Desktop;

public sealed class DesktopDietAndCharpaneTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Charpane_formats_buffed_base_equal_and_missing_main_stats_and_organ_limits()
    {
        var withStats = new Status("Tester", 13, 12345, 50, Now)
        {
            Hp = 100, MaxHp = 200, Mp = 50, MaxMp = 100,
            Muscle = new StatValue(210, 150),
            Mysticality = new StatValue(160, 160),
            Moxie = null,
            Fullness = new global::KoLibri.OrganState(3, 20),
            Inebriety = new global::KoLibri.OrganState(4, 19),
            Spleen = new global::KoLibri.OrganState(2, 15)
        };

        var state = CharpaneState.FromStatus(withStats, "Main", Now);
        Assert.True(state.HasStats);
        Assert.Equal("Muscle 210 (150)", state.Muscle);
        Assert.Equal("Mysticality 160", state.Mysticality);
        Assert.Equal("Moxie —", state.Moxie);
        Assert.Equal("Fullness 3 / 20", state.Fullness);
        Assert.Equal("Drunkenness 4 / 19", state.Drunk);
        Assert.Equal("Spleen 2 / 15", state.Spleen);

        var withoutStats = new Status("Tester", 5, 100, 10, Now);
        var bare = CharpaneState.FromStatus(withoutStats, "Main", Now);
        Assert.False(bare.HasStats);
        Assert.Equal("Muscle —", bare.Muscle);
        Assert.Equal("Mysticality —", bare.Mysticality);
        Assert.Equal("Moxie —", bare.Moxie);
    }

    [Fact]
    public void Inventory_sorts_by_adventures_per_organ_with_non_consumables_after_consumables()
    {
        var vm = InventoryTestCatalog.Build(
            InventoryTestCatalog.Item("25", "meat paste", 50),
            InventoryTestCatalog.Item("471", "hot wing", 5),                 // 1.0 adv/full
            InventoryTestCatalog.Item("682", "a little sump'm sump'm", 2),   // 3.0 adv/drunk
            InventoryTestCatalog.Item("10862", "\"caramel\" orange", 3),     // 4.0 adv/full
            InventoryTestCatalog.Item("1", "seal-clubbing club", 1));

        vm.SortBy(InventorySortKey.AdventuresPerOrgan);
        Assert.True(vm.SortDescending);
        Assert.Equal(
            new[] { "\"caramel\" orange", "a little sump'm sump'm", "hot wing", "meat paste", "seal-clubbing club" },
            vm.Items.Select(i => i.Name).ToArray());
        Assert.Equal("4.0 adv/full", vm.Items[0].AdventuresPerOrganText);
        Assert.Equal("3.0 adv/drunk", vm.Items[1].AdventuresPerOrganText);
        Assert.Equal(string.Empty, vm.Items[3].AdventuresPerOrganText);

        // Second click flips consumable order ascending, while non-consumables remain cleanly at the bottom.
        vm.SortBy(InventorySortKey.AdventuresPerOrgan);
        Assert.False(vm.SortDescending);
        Assert.Equal(
            new[] { "hot wing", "a little sump'm sump'm", "\"caramel\" orange", "meat paste", "seal-clubbing club" },
            vm.Items.Select(i => i.Name).ToArray());
    }

    [Fact]
    public void Inventory_adv_per_organ_groups_all_consumables_before_non_consumables_and_breaks_ties_stably_by_item_id()
    {
        // #10207 is a Food item with size 0 (no computable AdventuresPerOrgan); it must STILL stay ahead of non-consumables (#25, #1).
        // #5140 is bracketed-ID [5140]astral energy drink (8 spleen, 29-35 adv -> 4.0 adv/spleen).
        // #10883 is bracketed-ID [10883]astral energy drink (5 spleen, 0 adv -> 0.0 adv/spleen).
        var vm = InventoryTestCatalog.Build(
            InventoryTestCatalog.Item("25", "meat paste", 10),
            InventoryTestCatalog.Item("10207", "[glitch season reward name]", 1),
            InventoryTestCatalog.Item("10883", "astral energy drink", 1),
            InventoryTestCatalog.Item("5140", "astral energy drink", 1),
            InventoryTestCatalog.Item("1", "seal-clubbing club", 1));

        // Verify #5140 and #10883 bracketed-ID lookup in Desktop too.
        var astral = vm.Items.First(i => i.ItemId == "5140");
        Assert.Equal(8, astral.OrganSize);
        Assert.Equal(29, astral.AdventuresMin);
        Assert.Equal(35, astral.AdventuresMax);

        var luckyAstral = vm.Items.First(i => i.ItemId == "10883");
        Assert.Equal(5, luckyAstral.OrganSize);
        Assert.Equal(0, luckyAstral.AdventuresMin);
        Assert.Equal(0, luckyAstral.AdventuresMax);

        vm.SortBy(InventorySortKey.AdventuresPerOrgan);
        Assert.True(vm.SortDescending);
        // Consumables first: #5140 (4.0), #10883 (0.0), #10207 (Food, null adv/organ), then non-consumables: #25, #1.
        Assert.Equal(new[] { "5140", "10883", "10207", "25", "1" }, vm.Items.Select(i => i.ItemId).ToArray());

        vm.SortBy(InventorySortKey.AdventuresPerOrgan);
        Assert.False(vm.SortDescending);
        // Ascending: #10883 (0.0), #5140 (4.0), #10207 (Food, null adv/organ), then non-consumables: #25, #1.
        Assert.Equal(new[] { "10883", "5140", "10207", "25", "1" }, vm.Items.Select(i => i.ItemId).ToArray());

        // Stable tie-breaker by ItemId regardless of input order when Adv/organ and Name are identical.
        var tieVm = new InventoryViewModel();
        tieVm.ApplySnapshot(
        [
            new DesktopInventoryItem { ItemId = "9002", Name = "mystery tart", Quantity = 1, KindLabel = "Food", OrganSize = 2, AdventuresMin = 4, AdventuresMax = 4 },
            new DesktopInventoryItem { ItemId = "9001", Name = "mystery tart", Quantity = 1, KindLabel = "Food", OrganSize = 2, AdventuresMin = 4, AdventuresMax = 4 },
            new DesktopInventoryItem { ItemId = "9003", Name = "mystery snack", Quantity = 1, KindLabel = "Food" },
            new DesktopInventoryItem { ItemId = "9000", Name = "aaa rock", Quantity = 1, KindLabel = "Misc" }
        ]);
        tieVm.SortBy(InventorySortKey.AdventuresPerOrgan);
        Assert.Equal(new[] { "9001", "9002", "9003", "9000" }, tieVm.Items.Select(i => i.ItemId).ToArray());
    }

    [Fact]
    public void Inventory_detail_shows_consumable_metadata_and_ode_or_milk_hints_only_when_status_is_loaded()
    {
        var vm = InventoryTestCatalog.Build(
            InventoryTestCatalog.Item("3178", "3vi1 pr0n m4nic0tti", 2),
            InventoryTestCatalog.Item("682", "a little sump'm sump'm", 2),
            InventoryTestCatalog.Item("25", "meat paste", 10));

        // Status not loaded / failed (ActiveEffects == null) -> metadata shown, but NO unsubstantiated Ode/Milk hint!
        Assert.Null(vm.ActiveEffects);
        vm.SelectedItem = vm.Items.First(i => i.ItemId == "3178");
        var foodBeforeLoad = vm.Detail!;
        Assert.True(foodBeforeLoad.IsConsumableOrgan);
        Assert.Equal("4 fullness", foodBeforeLoad.SizeText);
        Assert.Equal("awesome", foodBeforeLoad.QualityText);
        Assert.Equal("Level 3", foodBeforeLoad.LevelText);
        Assert.Equal("11–16 (avg 13.5)", foodBeforeLoad.AdventuresText);
        Assert.Equal("3.4 adv/full", foodBeforeLoad.AdventuresPerOrganText);
        Assert.Null(foodBeforeLoad.ConsumableHint);

        vm.SelectedItem = vm.Items.First(i => i.ItemId == "682");
        Assert.Null(vm.Detail!.ConsumableHint);

        // Status loaded with no active effects (empty, non-null) -> food warns about Got Milk, drink warns about Ode to Booze.
        vm.ActiveEffects = Array.Empty<string>();
        var drinkDetail = vm.Detail!;
        Assert.Equal("4 inebriety", drinkDetail.SizeText);
        Assert.Equal("3.0 adv/drunk", drinkDetail.AdventuresPerOrganText);
        Assert.NotNull(drinkDetail.ConsumableHint);
        Assert.Contains("Ode to Booze", drinkDetail.ConsumableHint);

        vm.SelectedItem = vm.Items.First(i => i.ItemId == "3178");
        var foodDetail = vm.Detail!;
        Assert.NotNull(foodDetail.ConsumableHint);
        Assert.Contains("Got Milk", foodDetail.ConsumableHint);

        // Activate both effects -> hints disappear.
        vm.ActiveEffects = ["Got Milk", "Ode to Booze"];
        Assert.Null(vm.Detail!.ConsumableHint);
        vm.SelectedItem = vm.Items.First(i => i.ItemId == "682");
        Assert.Null(vm.Detail!.ConsumableHint);

        // Failed status refresh resets ActiveEffects to null -> no hint shown.
        vm.ActiveEffects = null;
        Assert.Null(vm.Detail!.ConsumableHint);

        // Non-consumable never has organ metadata or diet hint.
        vm.ActiveEffects = Array.Empty<string>();
        vm.SelectedItem = vm.Items.First(i => i.ItemId == "25");
        Assert.False(vm.Detail!.IsConsumableOrgan);
        Assert.Null(vm.Detail.ConsumableHint);
    }
}
