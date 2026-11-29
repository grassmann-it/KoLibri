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
    public void Inventory_detail_shows_consumable_metadata_and_ode_or_milk_hints()
    {
        var vm = InventoryTestCatalog.Build(
            InventoryTestCatalog.Item("3178", "3vi1 pr0n m4nic0tti", 2),
            InventoryTestCatalog.Item("682", "a little sump'm sump'm", 2),
            InventoryTestCatalog.Item("25", "meat paste", 10));

        // No active effects -> food warns about Got Milk, drink warns about Ode to Booze, non-consumable has no hint.
        vm.SelectedItem = vm.Items.First(i => i.ItemId == "3178");
        var foodDetail = vm.Detail!;
        Assert.True(foodDetail.IsConsumableOrgan);
        Assert.Equal("4 fullness", foodDetail.SizeText);
        Assert.Equal("awesome", foodDetail.QualityText);
        Assert.Equal("Level 3", foodDetail.LevelText);
        Assert.Equal("11–16 (avg 13.5)", foodDetail.AdventuresText);
        Assert.Equal("3.4 adv/full", foodDetail.AdventuresPerOrganText);
        Assert.NotNull(foodDetail.ConsumableHint);
        Assert.Contains("Got Milk", foodDetail.ConsumableHint);

        vm.SelectedItem = vm.Items.First(i => i.ItemId == "682");
        var drinkDetail = vm.Detail!;
        Assert.Equal("4 inebriety", drinkDetail.SizeText);
        Assert.Equal("3.0 adv/drunk", drinkDetail.AdventuresPerOrganText);
        Assert.NotNull(drinkDetail.ConsumableHint);
        Assert.Contains("Ode to Booze", drinkDetail.ConsumableHint);

        // Activate both effects -> hints disappear.
        vm.ActiveEffects = ["Got Milk", "Ode to Booze"];
        Assert.Null(vm.Detail!.ConsumableHint);
        vm.SelectedItem = vm.Items.First(i => i.ItemId == "3178");
        Assert.Null(vm.Detail!.ConsumableHint);

        // Non-consumable never has organ metadata or diet hint.
        vm.ActiveEffects = Array.Empty<string>();
        vm.SelectedItem = vm.Items.First(i => i.ItemId == "25");
        Assert.False(vm.Detail!.IsConsumableOrgan);
        Assert.Null(vm.Detail.ConsumableHint);
    }
}
