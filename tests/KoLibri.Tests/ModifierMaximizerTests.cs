using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests;

public sealed class ModifierMaximizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static KoLmafiaCatalog BuildCatalog(
        MafiaItemRecord[] items,
        MafiaEquipmentRecord[]? equipment = null,
        MafiaModifierRecord[]? modifiers = null)
        => new(
            Monsters: Array.Empty<MafiaMonsterRecord>(),
            Items: items,
            Skills: Array.Empty<MafiaSkillRecord>(),
            Adventures: Array.Empty<MafiaAdventureRecord>(),
            Zones: Array.Empty<MafiaZoneRecord>(),
            Effects: Array.Empty<MafiaEffectRecord>(),
            Modifiers: modifiers ?? Array.Empty<MafiaModifierRecord>(),
            Concoctions: Array.Empty<MafiaConcoctionRecord>(),
            MonsterParts: Array.Empty<MafiaMonsterPartRecord>(),
            Restores: Array.Empty<MafiaRestoreRecord>(),
            LoadedAt: Now,
            SourcePath: "test")
        {
            Equipment = equipment ?? Array.Empty<MafiaEquipmentRecord>()
        };

    private static MafiaItemRecord Item(int id, string name, string slotUse) => new()
    {
        Id = id.ToString(),
        Name = name,
        PrimaryUse = [slotUse]
    };

    private static MafiaModifierRecord Mod(string name, string mods) => new()
    {
        Header = "Item",
        Description = name,
        Extras = [mods]
    };

    private static Equipment EmptyEquipment(params (EquipSlot Slot, int? ItemId)[] entries)
    {
        var map = new Dictionary<EquipSlot, ItemRef?>();
        foreach (var (slot, id) in entries)
            map[slot] = id is { } v ? new ItemRef(v) : null;
        return new Equipment(map, Now);
    }

    private static Inventory Inv(params (int Id, string Name, int Qty)[] items)
        => new(items.Select(i => new InventoryItem(i.Id, i.Name, i.Qty)).ToArray(), Now);

    private static Status BaseStatus(int mus = 100, int mys = 100, int mox = 100, int? familiarId = 15, string[]? skills = null)
        => new("Tester", 13, 5000, 40, Now)
        {
            Muscle = new StatValue(mus + 20, mus),
            Mysticality = new StatValue(mys + 20, mys),
            Moxie = new StatValue(mox + 20, mox),
            FamiliarId = familiarId,
            Skills = skills
        };

    [Theory]
    [InlineData("+item", ModifierGoal.ItemDrop, 101, 25)]
    [InlineData("Item Drop", ModifierGoal.ItemDrop, 101, 25)]
    [InlineData("+meat", ModifierGoal.MeatDrop, 102, 40)]
    [InlineData("Meat Drop", ModifierGoal.MeatDrop, 102, 40)]
    [InlineData("+adventures", ModifierGoal.Adventures, 103, 5)]
    [InlineData("adv", ModifierGoal.Adventures, 103, 5)]
    [InlineData("+ml", ModifierGoal.MonsterLevel, 104, 30)]
    [InlineData("Monster Level", ModifierGoal.MonsterLevel, 104, 30)]
    [InlineData("+init", ModifierGoal.Initiative, 105, 50)]
    [InlineData("Initiative", ModifierGoal.Initiative, 105, 50)]
    [InlineData("hot res", ModifierGoal.HotResistance, 106, 4)]
    [InlineData("cold res", ModifierGoal.ColdResistance, 107, 4)]
    [InlineData("spooky res", ModifierGoal.SpookyResistance, 108, 4)]
    [InlineData("stench res", ModifierGoal.StenchResistance, 109, 4)]
    [InlineData("sleaze res", ModifierGoal.SleazeResistance, 110, 4)]
    [InlineData("all res", ModifierGoal.AllResistance, 111, 15)]
    public void Supports_every_goal_and_alias_including_elemental_and_all_resistance(
        string goalInput, ModifierGoal expectedGoal, int expectedHatId, int expectedScore)
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(101, "item crown", "hat"),
                Item(102, "meat crown", "hat"),
                Item(103, "adv crown", "hat"),
                Item(104, "ml crown", "hat"),
                Item(105, "init crown", "hat"),
                Item(106, "hot crown", "hat"),
                Item(107, "cold crown", "hat"),
                Item(108, "spooky crown", "hat"),
                Item(109, "stench crown", "hat"),
                Item(110, "sleaze crown", "hat"),
                Item(111, "prismatic crown", "hat") // All Resistance: +3 -> 3 per element, 15 total across all 5
            ],
            modifiers:
            [
                Mod("item crown", "Item Drop: +25"),
                Mod("meat crown", "Meat Drop: +40"),
                Mod("adv crown", "Adventures: +5"),
                Mod("ml crown", "Monster Level: +30"),
                Mod("init crown", "Initiative: +50"),
                Mod("hot crown", "Hot Resistance: +4"),
                Mod("cold crown", "Cold Resistance: +4"),
                Mod("spooky crown", "Spooky Resistance: +4"),
                Mod("stench crown", "Stench Resistance: +4"),
                Mod("sleaze crown", "Sleaze Resistance: +4"),
                Mod("prismatic crown", "All Resistance: +3")
            ]);

        var inv = Inv(
            (101, "item crown", 1), (102, "meat crown", 1), (103, "adv crown", 1),
            (104, "ml crown", 1), (105, "init crown", 1), (106, "hot crown", 1),
            (107, "cold crown", 1), (108, "spooky crown", 1), (109, "stench crown", 1),
            (110, "sleaze crown", 1), (111, "prismatic crown", 1));

        var result = ModifierMaximizer.Maximize(catalog, BaseStatus(), EmptyEquipment(), inv, goalInput);

        Assert.Equal(expectedGoal, result.Goal);
        Assert.Equal(new ItemRef(expectedHatId), result.ProposedSlots[EquipSlot.Hat]);
        Assert.Equal(expectedScore, result.ProposedScore);
        Assert.Equal(expectedScore, result.TotalDelta);
        Assert.Single(result.Changes);
        Assert.Single(result.OrderedSteps);
    }

    [Fact]
    public void Two_handed_weapon_forbids_offhand_and_emits_unequip_offhand_before_equip_weapon()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(201, "short dagger", "weapon"),
                Item(202, "lucky shield", "offhand"),
                Item(203, "giant halberd", "weapon")
            ],
            equipment:
            [
                new MafiaEquipmentRecord { ItemId = "201", Name = "short dagger", WeaponType = "1-handed knife" },
                new MafiaEquipmentRecord { ItemId = "202", Name = "lucky shield", WeaponType = "shield: 5" },
                new MafiaEquipmentRecord { ItemId = "203", Name = "giant halberd", WeaponType = "2-handed polearm" }
            ],
            modifiers:
            [
                Mod("short dagger", "Item Drop: +10"),
                Mod("lucky shield", "Item Drop: +15"),
                Mod("giant halberd", "Item Drop: +40")
            ]);

        var current = EmptyEquipment((EquipSlot.Weapon, 201), (EquipSlot.OffHand, 202));
        var inv = Inv((203, "giant halberd", 1));

        var result = ModifierMaximizer.Maximize(catalog, BaseStatus(), current, inv, ModifierGoal.ItemDrop);

        Assert.Equal(25m, result.CurrentScore);
        Assert.Equal(40m, result.ProposedScore);
        Assert.Equal(15m, result.TotalDelta);
        Assert.Equal(new ItemRef(203), result.ProposedSlots[EquipSlot.Weapon]);
        Assert.Null(result.ProposedSlots[EquipSlot.OffHand]);

        // OrderedSteps MUST unequip OffHand before equipping the 2-handed Weapon!
        Assert.Equal(2, result.OrderedSteps.Count);
        Assert.Equal(new MaximizerStep(MaximizerStepKind.Unequip, EquipSlot.OffHand, 202, "lucky shield"), result.OrderedSteps[0]);
        Assert.Equal(new MaximizerStep(MaximizerStepKind.Equip, EquipSlot.Weapon, 203, "giant halberd"), result.OrderedSteps[1]);
    }

    [Fact]
    public void One_handed_plus_offhand_beats_weaker_two_handed_weapon_and_orders_weapon_before_offhand()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(201, "short dagger", "weapon"),
                Item(202, "lucky shield", "offhand"),
                Item(203, "giant halberd", "weapon")
            ],
            equipment:
            [
                new MafiaEquipmentRecord { ItemId = "201", Name = "short dagger", WeaponType = "1-handed knife" },
                new MafiaEquipmentRecord { ItemId = "202", Name = "lucky shield", WeaponType = "shield: 5" },
                new MafiaEquipmentRecord { ItemId = "203", Name = "giant halberd", WeaponType = "2-handed polearm" }
            ],
            modifiers:
            [
                Mod("short dagger", "Item Drop: +20"),
                Mod("lucky shield", "Item Drop: +25"),
                Mod("giant halberd", "Item Drop: +30")
            ]);

        // Currently wearing the 2H weapon; switching to 1H + OffHand must equip Weapon before OffHand.
        var current = EmptyEquipment((EquipSlot.Weapon, 203));
        var inv = Inv((201, "short dagger", 1), (202, "lucky shield", 1));

        var result = ModifierMaximizer.Maximize(catalog, BaseStatus(), current, inv, ModifierGoal.ItemDrop);

        Assert.Equal(30m, result.CurrentScore);
        Assert.Equal(45m, result.ProposedScore);
        Assert.Equal(new ItemRef(201), result.ProposedSlots[EquipSlot.Weapon]);
        Assert.Equal(new ItemRef(202), result.ProposedSlots[EquipSlot.OffHand]);
        Assert.Equal(2, result.OrderedSteps.Count);
        Assert.Equal(EquipSlot.Weapon, result.OrderedSteps[0].Slot);
        Assert.Equal(EquipSlot.OffHand, result.OrderedSteps[1].Slot);
    }

    [Fact]
    public void Enforces_single_equip_and_owned_plus_equipped_accessory_limits()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(301, "unique amulet", "accessory"),
                Item(302, "silver ring", "accessory"),
                Item(303, "bronze ring", "accessory")
            ],
            modifiers:
            [
                Mod("unique amulet", "Item Drop: +50, Single Equip"),
                Mod("silver ring", "Item Drop: +20"),
                Mod("bronze ring", "Item Drop: +10")
            ]);

        // Player owns 3 unique amulets (Single Equip -> max 1), wears 1 silver ring and owns 1 more (total 2 -> max 2), plus 5 bronze rings.
        var current = EmptyEquipment((EquipSlot.Accessory2, 302));
        var inv = Inv((301, "unique amulet", 3), (302, "silver ring", 1), (303, "bronze ring", 5));

        var result = ModifierMaximizer.Maximize(catalog, BaseStatus(), current, inv, ModifierGoal.ItemDrop);

        var proposedAccs = new[]
        {
            result.ProposedSlots[EquipSlot.Accessory1],
            result.ProposedSlots[EquipSlot.Accessory2],
            result.ProposedSlots[EquipSlot.Accessory3]
        };

        Assert.Equal(1, proposedAccs.Count(a => a == new ItemRef(301)));
        Assert.Equal(2, proposedAccs.Count(a => a == new ItemRef(302)));
        // Silver ring already worn in Accessory2 should stay in Accessory2 (no needless swap).
        Assert.Equal(new ItemRef(302), result.ProposedSlots[EquipSlot.Accessory2]);
        Assert.Equal(90m, result.ProposedScore);
        Assert.Equal(70m, result.TotalDelta);
        Assert.Equal(2, result.OrderedSteps.Count);
    }

    [Fact]
    public void Excludes_items_whose_base_stat_requirement_exceeds_character_base_stat()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(401, "heavy helm", "hat"),
                Item(402, "arcane robe", "pants"),
                Item(403, "moxie boots", "back"),
                Item(404, "light cap", "hat")
            ],
            equipment:
            [
                new MafiaEquipmentRecord { ItemId = "401", Name = "heavy helm", RequirementStat = "Mus", RequirementValue = 110 },
                new MafiaEquipmentRecord { ItemId = "402", Name = "arcane robe", RequirementStat = "Mys", RequirementValue = 105 },
                new MafiaEquipmentRecord { ItemId = "403", Name = "moxie boots", RequirementStat = "Mox", RequirementValue = 101 },
                new MafiaEquipmentRecord { ItemId = "404", Name = "light cap", RequirementStat = "Mus", RequirementValue = 90 }
            ],
            modifiers:
            [
                Mod("heavy helm", "Meat Drop: +100"),
                Mod("arcane robe", "Meat Drop: +100"),
                Mod("moxie boots", "Meat Drop: +100"),
                Mod("light cap", "Meat Drop: +15")
            ]);

        // Buffed stats are 120, but BASE stats are 100 -> items requiring 110/105/101 MUST be excluded!
        var status = BaseStatus(mus: 100, mys: 100, mox: 100);
        var inv = Inv((401, "heavy helm", 1), (402, "arcane robe", 1), (403, "moxie boots", 1), (404, "light cap", 1));

        var result = ModifierMaximizer.Maximize(catalog, status, EmptyEquipment(), inv, ModifierGoal.MeatDrop);

        Assert.Equal(new ItemRef(404), result.ProposedSlots[EquipSlot.Hat]);
        Assert.Null(result.ProposedSlots[EquipSlot.Pants]);
        Assert.Null(result.ProposedSlots[EquipSlot.Back]);
        Assert.Equal(15m, result.ProposedScore);
    }

    [Fact]
    public void Shirt_slot_is_untouched_without_torso_awaregness_and_optimized_with_skill_or_worn_shirt()
    {
        var catalog = BuildCatalog(
            items: [Item(501, "lucky shirt", "shirt"), Item(502, "plain shirt", "shirt")],
            modifiers: [Mod("lucky shirt", "Item Drop: +30"), Mod("plain shirt", "Item Drop: +5")]);

        var inv = Inv((501, "lucky shirt", 1));

        var withoutSkill = ModifierMaximizer.Maximize(catalog, BaseStatus(skills: ["The Ode to Booze"]), EmptyEquipment(), inv, ModifierGoal.ItemDrop);
        Assert.Null(withoutSkill.ProposedSlots[EquipSlot.Shirt]);
        Assert.Empty(withoutSkill.Changes);

        var withSkill = ModifierMaximizer.Maximize(catalog, BaseStatus(skills: ["Torso Awaregness"]), EmptyEquipment(), inv, ModifierGoal.ItemDrop);
        Assert.Equal(new ItemRef(501), withSkill.ProposedSlots[EquipSlot.Shirt]);
        Assert.Equal(30m, withSkill.TotalDelta);

        var withWornShirt = ModifierMaximizer.Maximize(catalog, BaseStatus(skills: []), EmptyEquipment((EquipSlot.Shirt, 502)), inv, ModifierGoal.ItemDrop);
        Assert.Equal(new ItemRef(501), withWornShirt.ProposedSlots[EquipSlot.Shirt]);
        Assert.Equal(25m, withWornShirt.TotalDelta);
    }

    [Fact]
    public void Familiar_slot_only_equips_generic_familiar_items_when_familiar_is_active()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(601, "amulet coin", "familiar"),
                Item(602, "species-only collar", "familiar")
            ],
            modifiers:
            [
                Mod("amulet coin", "Meat Drop: +50, Generic"),
                Mod("species-only collar", "Meat Drop: +90")
            ]);

        var inv = Inv((601, "amulet coin", 1), (602, "species-only collar", 1));

        var noFamiliar = ModifierMaximizer.Maximize(catalog, BaseStatus(familiarId: 0), EmptyEquipment(), inv, ModifierGoal.MeatDrop);
        Assert.Null(noFamiliar.ProposedSlots[EquipSlot.Familiar]);

        var withFamiliar = ModifierMaximizer.Maximize(catalog, BaseStatus(familiarId: 15), EmptyEquipment(), inv, ModifierGoal.MeatDrop);
        Assert.Equal(new ItemRef(601), withFamiliar.ProposedSlots[EquipSlot.Familiar]);
        Assert.Equal(50m, withFamiliar.TotalDelta);
    }

    [Fact]
    public async Task CharacterActions_reads_familiars_outfits_and_saves_custom_outfit_with_guard()
    {
        var kol = new FakeKol()
            .On("GET familiar.php", """
                <html><body><b>Current Familiar:</b><table><tr>
                <td><img onClick='fam(15)'></td>
                <td><b>Sparkles</b>, the 20-pound Baby Gravy Fairy (<a href="familiar.php?action=putback&pwd=abc">put back in terrarium</a>)</td>
                </tr></table></body></html>
                """)
            .On("GET inventory.php", """
                <html><body><select name="whichoutfit">
                  <option value="0">(select)</option>
                  <option value="-1">Farm Set</option>
                  <option value="4">Knob Goblin Harem Girl Disguise</option>
                </select></body></html>
                """)
            .On("POST inv_equip.php", "<html><body>Your custom outfit has been saved.</body></html>");

        var guard = new RecordingGuard();
        await using var client = TestClient.Create(kol, guard: guard);
        await using var session = await client.OpenAsync("main");

        var familiars = await session.Character.GetFamiliarsAsync();
        Assert.Single(familiars);
        Assert.Equal(15, familiars[0].FamiliarId);
        Assert.Equal("Baby Gravy Fairy", familiars[0].Species);
        Assert.True(familiars[0].IsActive);

        var outfits = await session.Character.GetOutfitsAsync();
        Assert.Equal(2, outfits.Count);
        Assert.Equal(-1, outfits[0].OutfitId);
        Assert.True(outfits[0].IsCustom);
        Assert.Equal(4, outfits[1].OutfitId);
        Assert.False(outfits[1].IsCustom);

        // Read-only calls never trigger IActionGuard or POST.
        Assert.Empty(guard.Checked);
        Assert.DoesNotContain(kol.Requests, r => r.Method == "POST");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => session.Character.WearOutfitAsync(0));
        await Assert.ThrowsAsync<ArgumentException>(() => session.Character.SaveOutfitAsync("   "));

        var saved = await session.Character.SaveOutfitAsync("Item Farm");
        Assert.Equal(ActionStatus.Done, saved.Status);
        Assert.Single(guard.Checked, a => a.Kind == GuardedActionKind.Equip);
        var post = Assert.Single(kol.Requests, r => r.Method == "POST" && r.Path.Contains("inv_equip.php"));
        Assert.Contains("action=customoutfit", post.Form);
        Assert.Contains("outfitname=Item+Farm", post.Form);
        Assert.Contains("which=2", post.Form);
        Assert.Contains("pwd=0123456789abcdef", post.Form);

        var worn = await session.Character.WearOutfitAsync(-1);
        Assert.Equal(ActionStatus.Done, worn.Status);
        Assert.Contains(kol.Requests, r => r.Method == "POST" && r.Form.Contains("whichoutfit=-1"));
    }
}
