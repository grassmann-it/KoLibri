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
        Assert.Contains("ajax=1", post.Form);
        Assert.Contains("action=customoutfit", post.Form);
        Assert.Contains("outfitname=Item+Farm", post.Form);
        Assert.Contains("which=2", post.Form);
        Assert.Contains("pwd=0123456789abcdef", post.Form);

        var worn = await session.Character.WearOutfitAsync(-1);
        Assert.Equal(ActionStatus.Done, worn.Status);
        Assert.Contains(kol.Requests, r => r.Method == "POST" && r.Form.Contains("whichoutfit=-1"));
    }

    private const string ForeignPage = "<html><head><title>Server Busy</title></head><body>Please wait a moment.</body></html>";
    private const string OutfitsPage = "<html><body><select name=whichoutfit><option value=0>(select)<option value=-1>Farm Set</select></body></html>";

    [Fact]
    public async Task GetOutfitsAsync_reads_once_more_when_kol_answers_with_a_foreign_page()
    {
        var kol = new FakeKol()
            .On("GET inventory.php", ForeignPage)
            .On("GET inventory.php", OutfitsPage);
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var outfits = await session.Character.GetOutfitsAsync();

        Assert.Equal(-1, Assert.Single(outfits).OutfitId);
        Assert.Equal(2, kol.Count("GET", "inventory.php"));
        Assert.DoesNotContain(kol.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task GetOutfitsAsync_reads_at_most_twice_and_names_the_foreign_page()
    {
        var kol = new FakeKol().On("GET inventory.php", ForeignPage);
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => session.Character.GetOutfitsAsync());

        Assert.Contains("recognizable equipment/outfits page", error.Message);
        Assert.Contains("'Server Busy'", error.Message);
        Assert.Equal(2, kol.Count("GET", "inventory.php"));
    }

    [Fact]
    public async Task GetFamiliarsAsync_reads_once_more_when_kol_answers_with_a_foreign_page()
    {
        var kol = new FakeKol()
            .On("GET familiar.php", ForeignPage)
            .On("GET familiar.php", """
                <html><body><b>Current Familiar:</b><table><tr>
                <td><img onClick='fam(15)'></td>
                <td><b>Sparkles</b>, the 20-pound Baby Gravy Fairy (<a href="familiar.php?action=putback&pwd=abc">put back in terrarium</a>)</td>
                </tr></table></body></html>
                """);
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var familiars = await session.Character.GetFamiliarsAsync();

        Assert.Equal(15, Assert.Single(familiars).FamiliarId);
        Assert.Equal(2, kol.Count("GET", "familiar.php"));
    }

    [Fact]
    public async Task Save_equip_and_unequip_return_unclear_on_empty_http_200_rejected_on_refusal_and_done_on_confirmation()
    {
        // Empty HTTP 200 body with unchanged equipment -> Unclear (never Done!).
        var emptyKol = new FakeKol()
            .On("POST inv_equip.php", "");
        await using (var client = TestClient.Create(emptyKol))
        await using (var session = await client.OpenAsync("main"))
        {
            var saveUnclear = await session.Character.SaveOutfitAsync("EmptyBody");
            Assert.Equal(ActionStatus.Unclear, saveUnclear.Status);

            var equipUnclear = await session.Character.EquipAsync(2624, EquipSlot.Hat);
            Assert.Equal(ActionStatus.Unclear, equipUnclear.Status);

            var unequipUnclear = await session.Character.UnequipAsync(EquipSlot.Hat);
            Assert.Equal(ActionStatus.Unclear, unequipUnclear.Status);
        }

        // Known refusal -> Rejected.
        var rejectedKol = new FakeKol()
            .On("POST inv_equip.php", "<html><body>You are not wearing any equipment!</body></html>")
            .On("POST inv_equip.php", "<html><body>You can't equip that item.</body></html>")
            .On("POST inv_equip.php", "<html><body>You are not wearing anything in that slot.</body></html>");
        await using (var client = TestClient.Create(rejectedKol))
        await using (var session = await client.OpenAsync("main"))
        {
            Assert.Equal(ActionStatus.Rejected, (await session.Character.SaveOutfitAsync("Naked")).Status);
            Assert.Equal(ActionStatus.Rejected, (await session.Character.EquipAsync(2624, EquipSlot.Hat)).Status);
            Assert.Equal(ActionStatus.Rejected, (await session.Character.UnequipAsync(EquipSlot.Hat)).Status);
        }

        // Valid confirmation -> Done (both explicit text AND verified slot change).
        var wornHat = "3";
        var okKol = new FakeKol()
            .On("GET api.php?what=status", (_, _) => FakeKol.Html(
                $$"""{"name":"Tester","playerid":"1001","level":7,"meat":10000,"adventures":50,"hp":100,"maxhp":100,"mp":40,"maxmp":50,"pwd":"0123456789abcdef","familiar":"0","equipment":{"hat":"{{wornHat}}","weapon":"0"},"effects":{} }"""))
            .On("POST inv_equip.php", (_, _) => FakeKol.Html("<html><body>Your custom outfit has been saved.</body></html>"))
            .On("POST inv_equip.php", (_, _) => { wornHat = "2624"; return FakeKol.Html("<html><body>You equip an item: bat hat.</body></html>"); })
            .On("POST inv_equip.php", (_, _) => { wornHat = "0"; return FakeKol.Html("<html><body>Item unequipped.</body></html>"); });
        await using (var client = TestClient.Create(okKol))
        await using (var session = await client.OpenAsync("main"))
        {
            Assert.Equal(ActionStatus.Done, (await session.Character.SaveOutfitAsync("Valid")).Status);
            Assert.Equal(ActionStatus.Done, (await session.Character.EquipAsync(2624, EquipSlot.Hat)).Status);
            Assert.Equal(ActionStatus.Done, (await session.Character.UnequipAsync(EquipSlot.Hat)).Status);

            // Incompatible slot and unknown catalog item ID rejected before sending any request.
            var postsBefore = okKol.Count("POST", "inv_equip.php");
            await Assert.ThrowsAsync<ArgumentException>(() => session.Character.EquipAsync(2624, EquipSlot.Pants));
            await Assert.ThrowsAsync<ArgumentException>(() => session.Character.EquipAsync(1, EquipSlot.OffHand));
            await Assert.ThrowsAsync<ArgumentException>(() => session.Character.EquipAsync(999999, EquipSlot.Pants));
            Assert.Equal(postsBefore, okKol.Count("POST", "inv_equip.php"));
        }
    }

    [Fact]
    public void Cross_slot_single_copy_on_familiar_and_offhand_is_never_double_planned()
    {
        var catalog = BuildCatalog(
            items:
            [
                new MafiaItemRecord { Id = "701", Name = "ivory cue ball", PrimaryUse = ["offhand"] },
                Item(702, "wooden buckler", "offhand"),
                Item(703, "amulet coin", "familiar")
            ],
            modifiers:
            [
                Mod("ivory cue ball", "Item Drop: +20"),
                Mod("wooden buckler", "Item Drop: +8"),
                Mod("amulet coin", "Item Drop: +30, Generic")
            ]);

        // Case 1: Only 1 copy of ivory cue ball (currently worn on active familiar), empty OffHand, no other familiar item.
        // Must NEVER be assigned to both Familiar and OffHand!
        var current = EmptyEquipment((EquipSlot.Familiar, 701));
        var resNoSpare = ModifierMaximizer.Maximize(catalog, BaseStatus(familiarId: 278), current, Inv((702, "wooden buckler", 1)), ModifierGoal.ItemDrop);
        Assert.Equal(1, resNoSpare.ProposedSlots.Values.Count(v => v == new ItemRef(701)));
        Assert.Equal(new ItemRef(701), resNoSpare.ProposedSlots[EquipSlot.Familiar]);
        Assert.Equal(new ItemRef(702), resNoSpare.ProposedSlots[EquipSlot.OffHand]);
        Assert.Equal(28m, resNoSpare.ProposedScore);

        // Case 2: Better generic familiar item (amulet coin +30) frees ivory cue ball (+20) to move into OffHand!
        // OrderedSteps MUST Unequip Familiar BEFORE Equipping OffHand with ivory cue ball!
        var resMove = ModifierMaximizer.Maximize(catalog, BaseStatus(familiarId: 278), current, Inv((703, "amulet coin", 1)), ModifierGoal.ItemDrop);
        Assert.Equal(1, resMove.ProposedSlots.Values.Count(v => v == new ItemRef(701)));
        Assert.Equal(new ItemRef(703), resMove.ProposedSlots[EquipSlot.Familiar]);
        Assert.Equal(new ItemRef(701), resMove.ProposedSlots[EquipSlot.OffHand]);
        Assert.Equal(50m, resMove.ProposedScore);
        var unequipFamIdx = resMove.OrderedSteps.ToList().FindIndex(s => s.Kind == MaximizerStepKind.Unequip && s.Slot == EquipSlot.Familiar);
        var equipOffIdx = resMove.OrderedSteps.ToList().FindIndex(s => s.Kind == MaximizerStepKind.Equip && s.Slot == EquipSlot.OffHand && s.Item == new ItemRef(701));
        Assert.True(unequipFamIdx >= 0 && equipOffIdx > unequipFamIdx, "Familiar must be unequipped before moving its sole item to OffHand.");
    }

    [Fact]
    public void Bracketed_item_id_prefixes_in_equipment_and_modifiers_are_indexed_by_id_without_bleeding()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(2268, "Staff of Fats", "weapon"),
                Item(7964, "Staff of Fats", "weapon"),
                Item(202, "lucky shield", "offhand")
            ],
            equipment:
            [
                new MafiaEquipmentRecord { ItemId = null, Name = "[2268]Staff of Fats", RequirementStat = "Mys", RequirementValue = 35, WeaponType = "2-handed staff" },
                new MafiaEquipmentRecord { ItemId = null, Name = "[7964]Staff of Fats", RequirementStat = "Mys", RequirementValue = 35, WeaponType = "2-handed staff" }
            ],
            modifiers:
            [
                Mod("[2268]Staff of Fats", "Item Drop: +40"),
                Mod("[7964]Staff of Fats", "Item Drop: +5"),
                Mod("lucky shield", "Item Drop: +10")
            ]);

        // Wearing lucky shield (+10) in OffHand; inventory has [2268]Staff of Fats (2-handed, +40) and [7964]Staff of Fats (2-handed, +5).
        // Must pick #2268 (+40), recognize it as 2-handed, and unequip OffHand before equipping Weapon!
        var res = ModifierMaximizer.Maximize(
            catalog,
            BaseStatus(mys: 50),
            EmptyEquipment((EquipSlot.OffHand, 202)),
            Inv((2268, "Staff of Fats", 1), (7964, "Staff of Fats", 1)),
            ModifierGoal.ItemDrop);

        Assert.Equal(new ItemRef(2268), res.ProposedSlots[EquipSlot.Weapon]);
        Assert.Null(res.ProposedSlots[EquipSlot.OffHand]);
        Assert.Equal(40m, res.ProposedScore);
        Assert.Equal(MaximizerStepKind.Unequip, res.OrderedSteps[0].Kind);
        Assert.Equal(EquipSlot.OffHand, res.OrderedSteps[0].Slot);
        Assert.Equal(MaximizerStepKind.Equip, res.OrderedSteps[1].Kind);
        Assert.Equal(new ItemRef(2268), res.OrderedSteps[1].Item);

        // If only #7964 (+5) is owned while wearing lucky shield (+10), #7964 must NOT inherit #2268's +40 modifier!
        var resOther = ModifierMaximizer.Maximize(
            catalog,
            BaseStatus(mys: 50),
            EmptyEquipment((EquipSlot.OffHand, 202)),
            Inv((7964, "Staff of Fats", 1)),
            ModifierGoal.ItemDrop);
        Assert.Null(resOther.ProposedSlots[EquipSlot.Weapon]);
        Assert.Equal(new ItemRef(202), resOther.ProposedSlots[EquipSlot.OffHand]);
        Assert.Equal(10m, resOther.ProposedScore);
    }

    [Fact]
    public void Familiar_compatibility_supports_species_equips_on_and_excludes_equipmentless_familiars()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(4649, "chiptune guitar", "familiar"),
                Item(9345, "amulet coin", "familiar")
            ],
            modifiers:
            [
                Mod("chiptune guitar", """Item Drop: +25, Equips On: "Mini-Hipster" """),
                Mod("amulet coin", "Item Drop: +10, Generic")
            ]) with
        {
            FamiliarSpecies = new Dictionary<string, string>
            {
                ["15"] = "Baby Gravy Fairy",
                ["136"] = "Mini-Hipster",
                ["281"] = "Ghost of Crimbo Cheer"
            }
        };

        var inv = Inv((4649, "chiptune guitar", 1), (9345, "amulet coin", 1));

        // Mini-Hipster (#136) CAN equip chiptune guitar (+25 > amulet coin +10).
        var hipster = ModifierMaximizer.Maximize(catalog, BaseStatus(familiarId: 136), EmptyEquipment(), inv, ModifierGoal.ItemDrop);
        Assert.Equal(new ItemRef(4649), hipster.ProposedSlots[EquipSlot.Familiar]);
        Assert.Equal(25m, hipster.ProposedScore);

        // Baby Gravy Fairy (#15) cannot equip chiptune guitar; picks generic amulet coin (+10).
        var fairy = ModifierMaximizer.Maximize(catalog, BaseStatus(familiarId: 15), EmptyEquipment(), inv, ModifierGoal.ItemDrop);
        Assert.Equal(new ItemRef(9345), fairy.ProposedSlots[EquipSlot.Familiar]);
        Assert.Equal(10m, fairy.ProposedScore);

        // Ghost of Crimbo Cheer (#281) cannot equip ANY familiar equipment (not even generic amulet coin).
        var ghost = ModifierMaximizer.Maximize(catalog, BaseStatus(familiarId: 281), EmptyEquipment(), inv, ModifierGoal.ItemDrop);
        Assert.Null(ghost.ProposedSlots[EquipSlot.Familiar]);
        Assert.Empty(ghost.Changes);
    }

    [Fact]
    public void Recognizes_canonical_torso_awareness_and_fails_closed_on_unknown_or_buffed_fallback_base_stats()
    {
        var catalog = BuildCatalog(
            items:
            [
                Item(501, "lucky shirt", "shirt"),
                Item(2624, "bat hat", "hat")
            ],
            equipment:
            [
                new MafiaEquipmentRecord { ItemId = "2624", Name = "bat hat", RequirementStat = "Mox", RequirementValue = 75 }
            ],
            modifiers:
            [
                Mod("lucky shirt", "Item Drop: +30"),
                Mod("bat hat", "Item Drop: +5")
            ]);

        // Canonical catalog skill name "Torso Awareness" (Skill 12) enables shirt optimization.
        var torsoStatus = BaseStatus(skills: ["Torso Awareness"]);
        var torsoRes = ModifierMaximizer.Maximize(catalog, torsoStatus, EmptyEquipment(), Inv((501, "lucky shirt", 1)), ModifierGoal.ItemDrop);
        Assert.Equal(new ItemRef(501), torsoRes.ProposedSlots[EquipSlot.Shirt]);

        // Unknown Moxie (null) -> bat hat (Mox: 75) MUST NOT be proposed (fail-closed!).
        var unknownMoxStatus = new Status("Tester", 13, 5000, 40, Now) { Moxie = null };
        var unknownRes = ModifierMaximizer.Maximize(catalog, unknownMoxStatus, EmptyEquipment(), Inv((2624, "bat hat", 1)), ModifierGoal.ItemDrop);
        Assert.Null(unknownRes.ProposedSlots[EquipSlot.Hat]);
        Assert.Empty(unknownRes.Changes);

        // Buffed-only fallback (no raw/base moxie) -> bat hat (Mox: 75) MUST NOT be proposed (fail-closed!).
        var buffedFallbackStatus = new Status("Tester", 13, 5000, 40, Now)
        {
            Moxie = new StatValue(120, 120),
            BaseMoxieIsBuffedFallback = true
        };
        var fallbackRes = ModifierMaximizer.Maximize(catalog, buffedFallbackStatus, EmptyEquipment(), Inv((2624, "bat hat", 1)), ModifierGoal.ItemDrop);
        Assert.Null(fallbackRes.ProposedSlots[EquipSlot.Hat]);
        Assert.Empty(fallbackRes.Changes);
    }

    [Fact]
    public void Worn_accessory_with_unknown_base_stat_is_preserved_without_equipping_extra_copies()
    {
        var catalog = BuildCatalog(
            items: [Item(1293, "lucky rabbit's foot", "accessory")],
            equipment: [new MafiaEquipmentRecord { ItemId = "1293", Name = "lucky rabbit's foot", RequirementStat = "Mys", RequirementValue = 10 }],
            modifiers: [Mod("lucky rabbit's foot", "Item Drop: +7")]);

        var unknownMysStatus = new Status("Tester", 13, 5000, 40, Now) { Mysticality = null };
        var current = EmptyEquipment((EquipSlot.Accessory1, 1293));
        // Wearing 1 copy + 1 extra copy in inventory: keep the worn copy (score 7), do NOT equip the extra copy from inventory.
        var res = ModifierMaximizer.Maximize(catalog, unknownMysStatus, current, Inv((1293, "lucky rabbit's foot", 1)), ModifierGoal.ItemDrop);
        Assert.Equal(new ItemRef(1293), res.ProposedSlots[EquipSlot.Accessory1]);
        Assert.Null(res.ProposedSlots[EquipSlot.Accessory2]);
        Assert.Equal(7m, res.CurrentScore);
        Assert.Equal(7m, res.ProposedScore);
        Assert.Empty(res.Changes);
        Assert.Empty(res.OrderedSteps);
    }
}
