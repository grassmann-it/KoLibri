using KoLibri.Desktop;
using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests.Desktop;

public sealed class DesktopMoodTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("kolibri-desktop-mood-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_state, recursive: true); } catch { }
    }

    private static KoLmafiaCatalog LoadCatalog() => new MafiaDataLoader().Load(AdventureKit.CatalogDirectory);

    [Fact]
    public void MoodEditor_saves_rejects_rest_and_switches_accounts_on_role_change()
    {
        var catalog = LoadCatalog();
        var vm = new MoodEditorViewModel(_state, catalog);
        vm.LoadForRole(AccountRole.Main);
        Assert.Empty(vm.Rows);

        vm.AddRow("Polka of Plenty", 5, "rest");
        Assert.False(vm.Save());
        Assert.True(vm.HasError);
        Assert.Contains("Resting is not allowed", vm.StatusMessage);

        vm.Rows[0].StepText = "skill:The Polka of Plenty";
        Assert.True(vm.Save());
        Assert.False(vm.HasError);

        // Switching to Mallbot loads an isolated moods.json
        vm.LoadForRole(AccountRole.Mallbot);
        Assert.Empty(vm.Rows);
        vm.AddRow("Empathy", 10, "cast Empathy of the Newt");
        Assert.True(vm.Save());

        // Switching back to Main restores Main's mood
        vm.LoadForRole(AccountRole.Main);
        Assert.Single(vm.Rows);
        Assert.Equal("Polka of Plenty", vm.Rows[0].EffectText);
        Assert.Equal("5", vm.Rows[0].MinTurnsText);

        // Switching to Mallbot again restores Mallbot's mood
        vm.LoadForRole(AccountRole.Mallbot);
        Assert.Single(vm.Rows);
        Assert.Equal("Empathy", vm.Rows[0].EffectText);
        Assert.Equal("10", vm.Rows[0].MinTurnsText);
    }

    [Fact]
    public void MoodEditor_Preview_evaluates_offline_against_cached_status_and_inventory()
    {
        var catalog = LoadCatalog();
        var vm = new MoodEditorViewModel(_state, catalog);
        vm.LoadForRole(AccountRole.Main);
        vm.AddRow("Polka of Plenty", 5, "skill:The Polka of Plenty");
        vm.AddRow("Empathy", 5, "cast Empathy of the Newt");

        var noStatus = vm.Preview(null, null);
        Assert.NotNull(noStatus);
        Assert.Empty(noStatus!);
        Assert.Contains("No cached character status", vm.StatusMessage);

        var status = new Status("Tester", 10, 1000, 50, DateTimeOffset.UtcNow)
        {
            Hp = 100, MaxHp = 100, Mp = 5, MaxMp = 50,
            Effects = [new ActiveEffect(63, "Polka of Plenty", 12)]
        };
        var previews = vm.Preview(status, null);
        Assert.NotNull(previews);
        Assert.Equal(2, previews!.Count);
        Assert.Equal("ok", previews[0].Verdict);
        Assert.Equal("no-mp", previews[1].Verdict);
        Assert.Equal("ok (12t)", vm.Rows[0].PreviewStatus);
        Assert.Equal("no MP (0t)", vm.Rows[1].PreviewStatus);
    }
}
