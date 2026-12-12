using KoLibri.Core.Spiel;
using Xunit;

namespace KoLibri.Core.Tests;

/// <summary>
/// <c>inventory.php?which=2</c> as KoL really writes it (live 2026-12-12): <c>&lt;select name=whichoutfit&gt;</c> and
/// <c>&lt;option value=33&gt;Name</c> without quotes or closing tags. The fixture is synthetic and minimal (no player data).
/// </summary>
public sealed class OutfitPageParserTests
{
    private static string Fixture()
    {
        var path = Path.Combine("Fixtures", "Html", "Outfits", "which2-unquoted-unclosed.html");
        Assert.True(File.Exists(path), $"Fixture file '{path}' is missing.");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Unquoted_unclosed_page_lists_standard_and_custom_outfits()
    {
        var outfits = KoLGearPageParser.ParseOutfits(Fixture());

        Assert.Equal(
            new[] { (-2, "Rollover & Adv", true), (-3, "Synthetic Farm Set", true), (7, "eXtreme Cold-Weather Gear", false), (33, "Frat Warrior Fatigues", false),
                    (5, "Knob Goblin Elite Guard Uniform", false), (4, "Knob Goblin Harem Girl Disguise", false), (32, "War Hippy Fatigues", false) }
                .OrderByDescending(o => o.Item3).ThenBy(o => o.Item2, StringComparer.OrdinalIgnoreCase).Select(o => (o.Item1, o.Item2, o.Item3)),
            outfits.Select(o => (o.OutfitId, o.Name, o.IsCustom)));
        Assert.DoesNotContain(outfits, o => o.OutfitId == 0);                              // "(select an outfit)"
        Assert.DoesNotContain(outfits, o => o.Name.Contains("Previous", StringComparison.Ordinal)); // automatic outfit, id -1 would collide with a custom one
    }

    [Fact]
    public void Expected_standard_outfits_are_found_by_id()
    {
        var byId = KoLGearPageParser.ParseOutfits(Fixture()).ToDictionary(o => o.OutfitId);
        Assert.Equal("eXtreme Cold-Weather Gear", byId[7].Name);
        Assert.Equal("Frat Warrior Fatigues", byId[33].Name);
        Assert.Equal("Knob Goblin Elite Guard Uniform", byId[5].Name);
        Assert.Equal("Knob Goblin Harem Girl Disguise", byId[4].Name);
    }

    [Fact]
    public void Closed_options_and_a_page_cut_off_inside_the_select_parse_the_same()
    {
        var closed = Fixture().Replace("<option value=", "</option><option value=", StringComparison.Ordinal);
        Assert.Equal(KoLGearPageParser.ParseOutfits(Fixture()).Select(o => o.OutfitId),
            KoLGearPageParser.ParseOutfits(closed).Select(o => o.OutfitId));

        // No </select>, no </form>: the page ended early; what was read is still listed.
        var cut = Fixture()[..(Fixture().IndexOf("</select>", StringComparison.Ordinal))];
        Assert.Equal(KoLGearPageParser.ParseOutfits(Fixture()).Select(o => o.OutfitId),
            KoLGearPageParser.ParseOutfits(cut).Select(o => o.OutfitId));
    }

    [Fact]
    public void Catalog_name_fills_an_empty_label_and_an_equipment_page_without_select_is_empty()
    {
        const string emptyLabel = "<html><body><b>Current Equipment:</b><select name=whichoutfit><option value=9></select></body></html>";
        Assert.Equal("Bugbear Costume", Assert.Single(KoLGearPageParser.ParseOutfits(emptyLabel, id => id == 9 ? "Bugbear Costume" : null)).Name);
        Assert.Empty(KoLGearPageParser.ParseOutfits("<html><body><b>Current Equipment:</b><form action=\"inv_equip.php\"></form></body></html>"));
    }
}
