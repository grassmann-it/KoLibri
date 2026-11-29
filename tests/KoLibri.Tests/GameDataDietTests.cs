using Xunit;

namespace KoLibri.Tests;

public sealed class GameDataDietTests
{
    [Fact]
    public async Task GameData_exposes_consumable_metadata_and_decodes_html_names()
    {
        var kol = new FakeKol();
        await using var client = TestClient.Create(kol);

        var orange = client.Data.Item(10862);
        Assert.NotNull(orange);
        Assert.Equal("\"caramel\" orange", orange!.Name);
        Assert.Equal(ItemUse.Food, orange.Use);
        Assert.Equal(1, orange.OrganSize);
        Assert.Equal(1, orange.LevelRequired);
        Assert.Equal("awesome", orange.Quality);
        Assert.Equal(4, orange.AdventuresMin);
        Assert.Equal(4, orange.AdventuresMax);
        Assert.Equal(4.0, orange.AverageAdventures, 3);
        Assert.Equal(4.0, orange.AdventuresPerOrgan, 3);

        var manicotti = client.Data.Item(3178);
        Assert.NotNull(manicotti);
        Assert.Equal(ItemUse.Food, manicotti!.Use);
        Assert.Equal(4, manicotti.OrganSize);
        Assert.Equal(3, manicotti.LevelRequired);
        Assert.Equal("awesome", manicotti.Quality);
        Assert.Equal(11, manicotti.AdventuresMin);
        Assert.Equal(16, manicotti.AdventuresMax);
        Assert.Equal(13.5, manicotti.AverageAdventures, 3);
        Assert.Equal(3.375, manicotti.AdventuresPerOrgan, 3);

        var drink = client.Data.Item(682);
        Assert.NotNull(drink);
        Assert.Equal(ItemUse.Drink, drink!.Use);
        Assert.Equal(4, drink.OrganSize);
        Assert.Equal(4, drink.LevelRequired);
        Assert.Equal("good", drink.Quality);
        Assert.Equal(10, drink.AdventuresMin);
        Assert.Equal(14, drink.AdventuresMax);
        Assert.Equal(12.0, drink.AverageAdventures, 3);
        Assert.Equal(3.0, drink.AdventuresPerOrgan, 3);

        var spleen = client.Data.Item(1154);
        Assert.NotNull(spleen);
        Assert.Equal("Breathetastic™ Premium Canned Air", spleen!.Name);
        Assert.Equal(ItemUse.Spleen, spleen.Use);
        Assert.Equal(5, spleen.OrganSize);
        Assert.Equal(13, spleen.LevelRequired);
        Assert.Equal("EPIC", spleen.Quality);
        Assert.Equal(20, spleen.AdventuresMin);
        Assert.Equal(25, spleen.AdventuresMax);
        Assert.Equal(22.5, spleen.AverageAdventures, 3);
        Assert.Equal(4.5, spleen.AdventuresPerOrgan, 3);

        var nonConsumable = client.Data.Item(2);
        Assert.NotNull(nonConsumable);
        Assert.Equal(0, nonConsumable!.OrganSize);
        Assert.Equal(0d, nonConsumable.AdventuresPerOrgan);

        // Bracketed ID entries in spleenhit.jsonl: [5140]astral energy drink and [10883]astral energy drink.
        var astralEnergy = client.Data.Item(5140);
        Assert.NotNull(astralEnergy);
        Assert.Equal(ItemUse.Spleen, astralEnergy!.Use);
        Assert.Equal(8, astralEnergy.OrganSize);
        Assert.Equal(29, astralEnergy.AdventuresMin);
        Assert.Equal(35, astralEnergy.AdventuresMax);

        var luckyAstralEnergy = client.Data.Item(10883);
        Assert.NotNull(luckyAstralEnergy);
        Assert.Equal(ItemUse.Spleen, luckyAstralEnergy!.Use);
        Assert.Equal(5, luckyAstralEnergy.OrganSize);
        Assert.Equal(0, luckyAstralEnergy.AdventuresMin);
        Assert.Equal(0, luckyAstralEnergy.AdventuresMax);
    }

    [Fact]
    public async Task Status_maps_stat_values_from_api_and_charsheet_fallback()
    {
        var kol = new FakeKol()
            .On("GET api.php?what=status",
                """{"name":"Tester","playerid":"1001","level":12,"meat":500,"adventures":30,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"muscle":"210","rawmuscle":"22500","mysticality":"185","rawmysticality":"25600","moxie":"140","rawmoxie":"19600","full":3,"fullnessmax":15,"drunk":2,"drunkmax":14,"spleen":1,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":{},"skills":[]}""");
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var status = await session.Character.GetStatusAsync(refresh: true);

        Assert.Equal(new StatValue(210, 150), status.Muscle);
        Assert.Equal(new StatValue(185, 160), status.Mysticality);
        Assert.Equal(new StatValue(140, 140), status.Moxie);
    }

    [Fact]
    public async Task Status_hides_organ_limit_when_current_reading_is_missing_and_preserves_untimed_effects()
    {
        var kol = new FakeKol()
            .On("GET api.php?what=status",
                """{"name":"Tester","playerid":"1001","level":12,"meat":500,"adventures":30,"hp":100,"maxhp":100,"mp":50,"maxmp":50,"fullnessmax":15,"drunk":2,"drunkmax":14,"spleenmax":15,"pwd":"0123456789abcdef","familiar":"0","equipment":{},"effects":["Ode to Booze"],"skills":[]}""");
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var status = await session.Character.GetStatusAsync(refresh: true);

        Assert.Equal(new OrganState(0, null), status.Fullness);
        Assert.Equal(new OrganState(2, 14), status.Inebriety);
        Assert.Equal(new OrganState(0, null), status.Spleen);
        Assert.Contains(status.Effects, e => e.Name == "Ode to Booze" && e.Turns > 0);
    }
}
