using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace KoLibri.Extras;

/// <summary>Supported optimization targets for <see cref="ModifierMaximizer"/>.</summary>
public enum ModifierGoal
{
    ItemDrop,
    MeatDrop,
    Adventures,
    MonsterLevel,
    Initiative,
    HotResistance,
    ColdResistance,
    SpookyResistance,
    StenchResistance,
    SleazeResistance,
    AllResistance
}

public enum MaximizerStepKind { Equip, Unequip }

/// <summary>One ordered equipment mutation required to reach the proposed loadout.</summary>
public sealed record MaximizerStep(
    MaximizerStepKind Kind,
    EquipSlot Slot,
    ItemRef? Item,
    string? ItemName);

/// <summary>Per-slot diff between the current and proposed equipment.</summary>
public sealed record MaximizerSlotChange(
    EquipSlot Slot,
    ItemRef? CurrentItem,
    string? CurrentItemName,
    ItemRef? ProposedItem,
    string? ProposedItemName,
    decimal CurrentValue,
    decimal ProposedValue,
    decimal Delta);

/// <summary>Deterministic loadout optimization result with slot deltas and safe execution steps.</summary>
public sealed record ModifierMaximizerResult(
    ModifierGoal Goal,
    string GoalLabel,
    decimal CurrentScore,
    decimal ProposedScore,
    decimal TotalDelta,
    IReadOnlyDictionary<EquipSlot, ItemRef?> CurrentSlots,
    IReadOnlyDictionary<EquipSlot, ItemRef?> ProposedSlots,
    IReadOnlyList<MaximizerSlotChange> Changes,
    IReadOnlyList<MaximizerStep> OrderedSteps);

/// <summary>
/// Pure, deterministic KoL loadout optimizer over <see cref="KoLmafiaCatalog"/>, current <see cref="Status"/>,
/// current <see cref="Equipment"/> and <see cref="Inventory"/>. Enforces Torso Awareness, 2-handed weapons,
/// global Single Equip and owned quantity limits across all slots, fail-closed base-stat requirements,
/// familiar equipment compatibility, and verified unequip-before-equip ordering.
/// </summary>
public static partial class ModifierMaximizer
{
    private static readonly ConditionalWeakTable<KoLmafiaCatalog, CatalogIndex> IndexCache = new();

    private static readonly EquipSlot[] AllSlots =
    [
        EquipSlot.Hat, EquipSlot.Back, EquipSlot.Shirt, EquipSlot.Weapon, EquipSlot.OffHand,
        EquipSlot.Pants, EquipSlot.Accessory1, EquipSlot.Accessory2, EquipSlot.Accessory3, EquipSlot.Familiar
    ];

    private static readonly EquipSlot[] AccessorySlots =
    [
        EquipSlot.Accessory1, EquipSlot.Accessory2, EquipSlot.Accessory3
    ];

    private static readonly string[] ElementalResistanceKeys =
    [
        "Hot Resistance", "Cold Resistance", "Spooky Resistance", "Stench Resistance", "Sleaze Resistance"
    ];

    // Familiars that cannot equip any familiar equipment (KoLmafia FamiliarData.canEquipAny + Black Cat / O.A.F.).
    private static readonly HashSet<int> NoEquipmentFamiliarIds = [54, 67, 93, 280, 281, 282];
    private static readonly HashSet<string> NoEquipmentFamiliarSpecies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Comma Chameleon",
        "O.A.F.",
        "Black Cat",
        "Ghost of Crimbo Carols",
        "Ghost of Crimbo Cheer",
        "Ghost of Crimbo Commerce"
    };

    public static IReadOnlyList<ModifierGoal> AllGoals { get; } =
    [
        ModifierGoal.ItemDrop,
        ModifierGoal.MeatDrop,
        ModifierGoal.Adventures,
        ModifierGoal.MonsterLevel,
        ModifierGoal.Initiative,
        ModifierGoal.HotResistance,
        ModifierGoal.ColdResistance,
        ModifierGoal.SpookyResistance,
        ModifierGoal.StenchResistance,
        ModifierGoal.SleazeResistance,
        ModifierGoal.AllResistance
    ];

    public static bool TryParseGoal(string? input, out ModifierGoal goal)
    {
        goal = default;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var normalized = Regex.Replace(input.Trim().ToLowerInvariant(), @"\s+", " ");
        if (normalized.StartsWith('+')) normalized = normalized[1..].Trim();

        switch (normalized)
        {
            case "item":
            case "item drop":
            case "itemdrop":
            case "items":
                goal = ModifierGoal.ItemDrop;
                return true;
            case "meat":
            case "meat drop":
            case "meatdrop":
                goal = ModifierGoal.MeatDrop;
                return true;
            case "adv":
            case "adventure":
            case "adventures":
                goal = ModifierGoal.Adventures;
                return true;
            case "ml":
            case "monster level":
            case "monsterlevel":
                goal = ModifierGoal.MonsterLevel;
                return true;
            case "init":
            case "initiative":
                goal = ModifierGoal.Initiative;
                return true;
            case "hot res":
            case "hotres":
            case "hot resistance":
                goal = ModifierGoal.HotResistance;
                return true;
            case "cold res":
            case "coldres":
            case "cold resistance":
                goal = ModifierGoal.ColdResistance;
                return true;
            case "spooky res":
            case "spookyres":
            case "spooky resistance":
                goal = ModifierGoal.SpookyResistance;
                return true;
            case "stench res":
            case "stenchres":
            case "stench resistance":
                goal = ModifierGoal.StenchResistance;
                return true;
            case "sleaze res":
            case "sleazeres":
            case "sleaze resistance":
                goal = ModifierGoal.SleazeResistance;
                return true;
            case "all res":
            case "allres":
            case "all resistance":
            case "all resistances":
            case "res":
                goal = ModifierGoal.AllResistance;
                return true;
            default:
                return false;
        }
    }

    public static ModifierGoal ParseGoal(string input)
    {
        if (TryParseGoal(input, out var goal)) return goal;
        throw new ArgumentException(
            $"Unknown maximizer goal '{input}'. Supported goals: +item, +meat, +adventures, +ml, +init, hot res, cold res, spooky res, stench res, sleaze res, all res.",
            nameof(input));
    }

    public static string GoalDisplayName(ModifierGoal goal) => goal switch
    {
        ModifierGoal.ItemDrop => "+item (Item Drop)",
        ModifierGoal.MeatDrop => "+meat (Meat Drop)",
        ModifierGoal.Adventures => "+adventures (Adventures)",
        ModifierGoal.MonsterLevel => "+ML (Monster Level)",
        ModifierGoal.Initiative => "+init (Initiative)",
        ModifierGoal.HotResistance => "Hot Resistance",
        ModifierGoal.ColdResistance => "Cold Resistance",
        ModifierGoal.SpookyResistance => "Spooky Resistance",
        ModifierGoal.StenchResistance => "Stench Resistance",
        ModifierGoal.SleazeResistance => "Sleaze Resistance",
        ModifierGoal.AllResistance => "All Resistance",
        _ => goal.ToString()
    };

    public static string GoalCliKey(ModifierGoal goal) => goal switch
    {
        ModifierGoal.ItemDrop => "item",
        ModifierGoal.MeatDrop => "meat",
        ModifierGoal.Adventures => "adventures",
        ModifierGoal.MonsterLevel => "ml",
        ModifierGoal.Initiative => "init",
        ModifierGoal.HotResistance => "hot res",
        ModifierGoal.ColdResistance => "cold res",
        ModifierGoal.SpookyResistance => "spooky res",
        ModifierGoal.StenchResistance => "stench res",
        ModifierGoal.SleazeResistance => "sleaze res",
        ModifierGoal.AllResistance => "all res",
        _ => goal.ToString().ToLowerInvariant()
    };

    public static ModifierMaximizerResult Maximize(
        KoLmafiaCatalog catalog,
        Status status,
        Equipment equipment,
        Inventory inventory,
        string goal,
        IReadOnlyCollection<string>? knownSkills = null)
        => Maximize(catalog, status, equipment, inventory, ParseGoal(goal), knownSkills);

    public static ModifierMaximizerResult Maximize(
        KoLmafiaCatalog catalog,
        Status status,
        Equipment equipment,
        Inventory inventory,
        ModifierGoal goal,
        IReadOnlyCollection<string>? knownSkills = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(equipment);
        ArgumentNullException.ThrowIfNull(inventory);

        var index = IndexCache.GetValue(catalog, static c => CatalogIndex.Build(c));
        var currentSlots = new Dictionary<EquipSlot, ItemRef?>(AllSlots.Length);
        foreach (var slot in AllSlots)
            currentSlots[slot] = equipment.Slots.TryGetValue(slot, out var worn) ? worn : null;

        // Available pool per item id = inventory stock + currently equipped occurrences.
        var availableCounts = new Dictionary<int, int>();
        var invCounts = new Dictionary<int, int>();
        foreach (var invItem in inventory.Items)
        {
            if (invItem.Quantity <= 0) continue;
            invCounts[invItem.Item.Id] = invCounts.GetValueOrDefault(invItem.Item.Id) + invItem.Quantity;
            availableCounts[invItem.Item.Id] = availableCounts.GetValueOrDefault(invItem.Item.Id) + invItem.Quantity;
        }
        foreach (var worn in currentSlots.Values)
        {
            if (worn is { Id: > 0 } w)
                availableCounts[w.Id] = availableCounts.GetValueOrDefault(w.Id) + 1;
        }

        // Precompute item info (score, flags, equip metadata, requirements) for all candidate items in pool.
        var pool = new Dictionary<int, CandidateItem>();
        foreach (var (itemId, totalOwned) in availableCounts)
        {
            var mafiaItem = index.FindItem(itemId);
            var itemName = mafiaItem?.Name
                ?? inventory.Items.FirstOrDefault(i => i.Item.Id == itemId)?.Name
                ?? $"Item #{itemId.ToString(CultureInfo.InvariantCulture)}";
            var equipRow = index.FindEquipment(itemId, itemName);
            var modSummary = index.EvaluateModifiers(itemId, itemName, goal);
            var isTwoHanded = IsMultiHandedWeapon(equipRow?.WeaponType);
            var meetsStats = MeetsStatRequirements(equipRow, status);
            var maxUsable = modSummary.SingleEquip ? Math.Min(1, totalOwned) : totalOwned;
            pool[itemId] = new CandidateItem(
                ItemId: itemId,
                Name: itemName,
                MafiaItem: mafiaItem,
                Score: modSummary.Score,
                SingleEquip: modSummary.SingleEquip,
                GenericFamiliarEquip: modSummary.GenericFamiliarEquip,
                EquipsOn: modSummary.EquipsOn,
                IsTwoHanded: isTwoHanded,
                MeetsStats: meetsStats,
                TotalOwned: totalOwned,
                MaxUsable: maxUsable);
        }

        // Shirt slot: only optimize if already wearing a shirt OR character knows Torso Awareness / Torso Awaregness / Best Dressed.
        var skills = knownSkills ?? status.Skills;
        var canWearShirt = currentSlots[EquipSlot.Shirt] is not null
            || (skills is not null && skills.Any(s =>
                string.Equals(s?.Trim(), "Torso Awareness", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s?.Trim(), "Torso Awaregness", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s?.Trim(), "Best Dressed", StringComparison.OrdinalIgnoreCase)));

        // Familiar slot: resolve active familiar species and verify it can wear familiar equipment.
        var activeFamiliarId = status.FamiliarId is > 0 ? status.FamiliarId : null;
        string? activeFamiliarSpecies = null;
        if (activeFamiliarId is { } famId)
        {
            if (catalog.FamiliarSpecies.TryGetValue(famId.ToString(CultureInfo.InvariantCulture), out var speciesRaw)
                && !string.IsNullOrWhiteSpace(speciesRaw))
            {
                activeFamiliarSpecies = CatalogIndex.Decode(speciesRaw);
            }
        }
        var canEquipFamiliar = activeFamiliarId is { } fid
            && !NoEquipmentFamiliarIds.Contains(fid)
            && (activeFamiliarSpecies is null || !NoEquipmentFamiliarSpecies.Contains(activeFamiliarSpecies));

        // Build per-slot eligible candidate lists.
        var hatCandidates = CollectSingleSlotCandidates("hat", currentSlots[EquipSlot.Hat], pool);
        var backCandidates = CollectSingleSlotCandidates("container", currentSlots[EquipSlot.Back], pool);
        var shirtCandidates = canWearShirt
            ? CollectSingleSlotCandidates("shirt", currentSlots[EquipSlot.Shirt], pool)
            : new List<ItemRef?> { currentSlots[EquipSlot.Shirt] };
        var pantsCandidates = CollectSingleSlotCandidates("pants", currentSlots[EquipSlot.Pants], pool);
        var familiarCandidates = canEquipFamiliar
            ? CollectFamiliarCandidates(currentSlots[EquipSlot.Familiar], activeFamiliarSpecies, pool)
            : new List<ItemRef?> { currentSlots[EquipSlot.Familiar] };
        var (weapon1HCandidates, weapon2HCandidates, offHandCandidates) = CollectWeaponAndOffHandCandidates(
            currentSlots[EquipSlot.Weapon], currentSlots[EquipSlot.OffHand], pool);
        var accessoryCandidateIds = CollectAccessoryCandidateIds(
            currentSlots[EquipSlot.Accessory1], currentSlots[EquipSlot.Accessory2], currentSlots[EquipSlot.Accessory3], pool);

        // Solve globally across all 10 slots so no item ever exceeds MaxUsable (and Single Equip <= 1 globally).
        var proposedSlots = SolveGlobally(
            currentSlots,
            pool,
            hatCandidates,
            backCandidates,
            shirtCandidates,
            pantsCandidates,
            familiarCandidates,
            weapon1HCandidates,
            weapon2HCandidates,
            offHandCandidates,
            accessoryCandidateIds);

        // Compute scores and changes.
        decimal ScoreOf(ItemRef? item)
            => item is { Id: > 0 } r && pool.TryGetValue(r.Id, out var c) ? c.Score : 0m;

        string? NameOf(ItemRef? item)
            => item is { Id: > 0 } r ? (pool.TryGetValue(r.Id, out var c) ? c.Name : $"Item #{r.Id.ToString(CultureInfo.InvariantCulture)}") : null;

        var currentScore = AllSlots.Sum(s => ScoreOf(currentSlots[s]));
        var proposedScore = AllSlots.Sum(s => ScoreOf(proposedSlots[s]));
        var changes = new List<MaximizerSlotChange>();

        foreach (var slot in AllSlots)
        {
            var cur = currentSlots[slot];
            var prop = proposedSlots[slot];
            if (cur == prop) continue;
            var curVal = ScoreOf(cur);
            var propVal = ScoreOf(prop);
            changes.Add(new MaximizerSlotChange(
                Slot: slot,
                CurrentItem: cur,
                CurrentItemName: NameOf(cur),
                ProposedItem: prop,
                ProposedItemName: NameOf(prop),
                CurrentValue: curVal,
                ProposedValue: propVal,
                Delta: propVal - curVal));
        }

        var orderedSteps = BuildOrderedSteps(currentSlots, proposedSlots, pool, invCounts, NameOf);

        return new ModifierMaximizerResult(
            Goal: goal,
            GoalLabel: GoalDisplayName(goal),
            CurrentScore: currentScore,
            ProposedScore: proposedScore,
            TotalDelta: proposedScore - currentScore,
            CurrentSlots: currentSlots,
            ProposedSlots: proposedSlots,
            Changes: changes,
            OrderedSteps: orderedSteps);
    }

    private static List<ItemRef?> CollectSingleSlotCandidates(
        string primaryUseKind,
        ItemRef? current,
        Dictionary<int, CandidateItem> pool)
    {
        var list = new List<ItemRef?>();
        var seen = new HashSet<int>();

        // null (empty slot) is always a valid option (needed for negative current gear or freeing contested items).
        list.Add(null);

        if (current is { Id: > 0 } cur && pool.TryGetValue(cur.Id, out var curCand) && curCand.Score >= 0m && seen.Add(cur.Id))
            list.Add(cur);

        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats) continue;
            if (!HasPrimaryUse(cand.MafiaItem, primaryUseKind)) continue;
            if (cand.Score > 0m || (cand.Score == 0m && cand.ItemId == current?.Id))
            {
                if (seen.Add(cand.ItemId))
                    list.Add(cand.ItemId);
            }
        }

        return list;
    }

    private static List<ItemRef?> CollectFamiliarCandidates(
        ItemRef? current,
        string? activeFamiliarSpecies,
        Dictionary<int, CandidateItem> pool)
    {
        var list = new List<ItemRef?> { null };
        var seen = new HashSet<int>();

        if (current is { Id: > 0 } cur && pool.TryGetValue(cur.Id, out var curCand) && curCand.Score >= 0m && seen.Add(cur.Id))
            list.Add(cur);

        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats) continue;
            if (!HasPrimaryUse(cand.MafiaItem, "familiar")) continue;
            var matchesSpecies = activeFamiliarSpecies is not null
                && cand.EquipsOn.Any(s => string.Equals(s, activeFamiliarSpecies, StringComparison.OrdinalIgnoreCase));
            if (!cand.GenericFamiliarEquip && !matchesSpecies && cand.ItemId != current?.Id)
                continue;
            if (cand.Score > 0m || (cand.Score == 0m && cand.ItemId == current?.Id))
            {
                if (seen.Add(cand.ItemId))
                    list.Add(cand.ItemId);
            }
        }

        return list;
    }

    private static (List<ItemRef?> Weapon1H, List<ItemRef?> Weapon2H, List<ItemRef?> OffHand) CollectWeaponAndOffHandCandidates(
        ItemRef? currentWeapon,
        ItemRef? currentOffHand,
        Dictionary<int, CandidateItem> pool)
    {
        var w1h = new List<ItemRef?> { null };
        var w2h = new List<ItemRef?>();
        var seen1H = new HashSet<int>();
        var seen2H = new HashSet<int>();

        if (currentWeapon is { Id: > 0 } cw && pool.TryGetValue(cw.Id, out var cwCand))
        {
            if (cwCand.IsTwoHanded)
            {
                if (cwCand.Score >= 0m && seen2H.Add(cw.Id))
                    w2h.Add(cw);
            }
            else if (cwCand.Score >= 0m && seen1H.Add(cw.Id))
            {
                w1h.Add(cw);
            }
        }

        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats) continue;
            if (!HasPrimaryUse(cand.MafiaItem, "weapon")) continue;
            if (cand.Score < 0m) continue;
            if (cand.Score == 0m && cand.ItemId != currentWeapon?.Id) continue;

            if (cand.IsTwoHanded)
            {
                if (seen2H.Add(cand.ItemId)) w2h.Add(cand.ItemId);
            }
            else
            {
                if (seen1H.Add(cand.ItemId)) w1h.Add(cand.ItemId);
            }
        }

        var offHand = CollectSingleSlotCandidates("offhand", currentOffHand, pool);
        return (w1h, w2h, offHand);
    }

    private static HashSet<int> CollectAccessoryCandidateIds(
        ItemRef? cur1, ItemRef? cur2, ItemRef? cur3, Dictionary<int, CandidateItem> pool)
    {
        var current = new[] { cur1, cur2, cur3 };
        var wornSet = new HashSet<int>();
        foreach (var w in current)
            if (w is { Id: > 0 } item) wornSet.Add(item.Id);

        var ids = new HashSet<int>();
        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0) continue;
            var isWorn = wornSet.Contains(cand.ItemId);
            if (!cand.MeetsStats && !isWorn) continue;
            if (!HasPrimaryUse(cand.MafiaItem, "accessory")) continue;
            if (cand.Score > 0m || (cand.Score == 0m && isWorn))
                ids.Add(cand.ItemId);
        }

        foreach (var w in current)
        {
            if (w is { Id: > 0 } item && pool.TryGetValue(item.Id, out var c) && c.MafiaItem is null && c.Score == 0m)
                ids.Add(item.Id);
        }

        return ids;
    }

    private static Dictionary<EquipSlot, ItemRef?> SolveGlobally(
        Dictionary<EquipSlot, ItemRef?> currentSlots,
        Dictionary<int, CandidateItem> pool,
        List<ItemRef?> hatCandidates,
        List<ItemRef?> backCandidates,
        List<ItemRef?> shirtCandidates,
        List<ItemRef?> pantsCandidates,
        List<ItemRef?> familiarCandidates,
        List<ItemRef?> weapon1HCandidates,
        List<ItemRef?> weapon2HCandidates,
        List<ItemRef?> offHandCandidates,
        HashSet<int> accessoryCandidateIds)
    {
        // 1. Fast path: compute per-group unconstrained optimum first.
        var unconstrained = new Dictionary<EquipSlot, ItemRef?>(AllSlots.Length)
        {
            [EquipSlot.Hat] = PickBestFromList(hatCandidates, currentSlots[EquipSlot.Hat], pool),
            [EquipSlot.Back] = PickBestFromList(backCandidates, currentSlots[EquipSlot.Back], pool),
            [EquipSlot.Shirt] = PickBestFromList(shirtCandidates, currentSlots[EquipSlot.Shirt], pool),
            [EquipSlot.Pants] = PickBestFromList(pantsCandidates, currentSlots[EquipSlot.Pants], pool),
            [EquipSlot.Familiar] = PickBestFromList(familiarCandidates, currentSlots[EquipSlot.Familiar], pool)
        };
        var (wep, off) = PickBestWeaponOffHandPair(
            weapon1HCandidates, weapon2HCandidates, offHandCandidates,
            currentSlots[EquipSlot.Weapon], currentSlots[EquipSlot.OffHand], pool);
        unconstrained[EquipSlot.Weapon] = wep;
        unconstrained[EquipSlot.OffHand] = off;
        var (a1, a2, a3) = PickBestAccessories(
            currentSlots[EquipSlot.Accessory1], currentSlots[EquipSlot.Accessory2], currentSlots[EquipSlot.Accessory3],
            pool, accessoryCandidateIds, reservedCounts: null);
        unconstrained[EquipSlot.Accessory1] = a1;
        unconstrained[EquipSlot.Accessory2] = a2;
        unconstrained[EquipSlot.Accessory3] = a3;

        if (!HasGlobalCountViolation(unconstrained, pool))
            return unconstrained;

        // 2. Identify contested item IDs (items appearing in >= 2 slot groups whose MaxUsable can be exceeded).
        var groupAppearances = new Dictionary<int, int>();
        void CountGroup(IEnumerable<int> ids)
        {
            foreach (var id in ids.Distinct())
                groupAppearances[id] = groupAppearances.GetValueOrDefault(id) + 1;
        }
        CountGroup(hatCandidates.Where(x => x.HasValue).Select(x => x!.Value.Id));
        CountGroup(backCandidates.Where(x => x.HasValue).Select(x => x!.Value.Id));
        CountGroup(shirtCandidates.Where(x => x.HasValue).Select(x => x!.Value.Id));
        CountGroup(pantsCandidates.Where(x => x.HasValue).Select(x => x!.Value.Id));
        CountGroup(familiarCandidates.Where(x => x.HasValue).Select(x => x!.Value.Id));
        CountGroup(weapon1HCandidates.Concat(weapon2HCandidates).Where(x => x.HasValue).Select(x => x!.Value.Id));
        CountGroup(offHandCandidates.Where(x => x.HasValue).Select(x => x!.Value.Id));
        CountGroup(accessoryCandidateIds);

        var contested = new HashSet<int>(
            groupAppearances.Where(kv => kv.Value > 1).Select(kv => kv.Key));

        // 3. Build compact option sets for every slot group.
        // Non-contested groups have exactly 1 option (their unconstrained optimum).
        // Contested groups keep all contested options + their single best non-contested fallback.
        var singleGroupSlots = new (EquipSlot Slot, List<ItemRef?> Options)[]
        {
            (EquipSlot.Hat, PruneSingleSlotOptions(hatCandidates, currentSlots[EquipSlot.Hat], contested, pool)),
            (EquipSlot.Back, PruneSingleSlotOptions(backCandidates, currentSlots[EquipSlot.Back], contested, pool)),
            (EquipSlot.Shirt, PruneSingleSlotOptions(shirtCandidates, currentSlots[EquipSlot.Shirt], contested, pool)),
            (EquipSlot.Pants, PruneSingleSlotOptions(pantsCandidates, currentSlots[EquipSlot.Pants], contested, pool)),
            (EquipSlot.Familiar, PruneSingleSlotOptions(familiarCandidates, currentSlots[EquipSlot.Familiar], contested, pool))
        };

        var weaponOffHandPairs = BuildPrunedWeaponOffHandPairs(
            weapon1HCandidates, weapon2HCandidates, offHandCandidates,
            currentSlots[EquipSlot.Weapon], currentSlots[EquipSlot.OffHand], contested, pool);

        // Precompute upper bounds for branch-and-bound pruning.
        var groupMaxScores = new decimal[singleGroupSlots.Length + 2];
        for (var i = 0; i < singleGroupSlots.Length; i++)
            groupMaxScores[i] = singleGroupSlots[i].Options.Max(o => ScoreOf(o, pool));
        groupMaxScores[singleGroupSlots.Length] = weaponOffHandPairs.Max(p => ScoreOf(p.Weapon, pool) + ScoreOf(p.OffHand, pool));
        groupMaxScores[singleGroupSlots.Length + 1] = ScoreOf(a1, pool) + ScoreOf(a2, pool) + ScoreOf(a3, pool);

        var suffixUpperBound = new decimal[groupMaxScores.Length + 1];
        for (var i = groupMaxScores.Length - 1; i >= 0; i--)
            suffixUpperBound[i] = suffixUpperBound[i + 1] + groupMaxScores[i];

        var working = new Dictionary<EquipSlot, ItemRef?>(AllSlots.Length);
        var usedCounts = new Dictionary<int, int>();
        Dictionary<EquipSlot, ItemRef?>? bestAssignment = null;
        var bestScore = decimal.MinValue;
        var bestChanges = int.MaxValue;
        var statesVisited = 0;
        const int MaxStates = 50_000;

        bool TryUse(ItemRef? item)
        {
            if (item is not { Id: > 0 } r) return true;
            var limit = pool.TryGetValue(r.Id, out var c) ? c.MaxUsable : 1;
            var used = usedCounts.GetValueOrDefault(r.Id);
            if (used >= limit) return false;
            usedCounts[r.Id] = used + 1;
            return true;
        }

        void Release(ItemRef? item)
        {
            if (item is not { Id: > 0 } r) return;
            var used = usedCounts.GetValueOrDefault(r.Id);
            if (used <= 1) usedCounts.Remove(r.Id);
            else usedCounts[r.Id] = used - 1;
        }

        void Search(int depth, decimal scoreSoFar, int changesSoFar)
        {
            if (statesVisited >= MaxStates) return;
            if (scoreSoFar + suffixUpperBound[depth] < bestScore) return;
            statesVisited++;

            if (depth < singleGroupSlots.Length)
            {
                var (slot, options) = singleGroupSlots[depth];
                var cur = currentSlots[slot];
                foreach (var opt in options)
                {
                    if (!TryUse(opt)) continue;
                    working[slot] = opt;
                    Search(depth + 1, scoreSoFar + ScoreOf(opt, pool), changesSoFar + (opt != cur ? 1 : 0));
                    Release(opt);
                }
                return;
            }

            if (depth == singleGroupSlots.Length)
            {
                var curW = currentSlots[EquipSlot.Weapon];
                var curO = currentSlots[EquipSlot.OffHand];
                foreach (var (w, o) in weaponOffHandPairs)
                {
                    if (!TryUse(w)) continue;
                    if (!TryUse(o))
                    {
                        Release(w);
                        continue;
                    }
                    working[EquipSlot.Weapon] = w;
                    working[EquipSlot.OffHand] = o;
                    var pairScore = ScoreOf(w, pool) + ScoreOf(o, pool);
                    var pairChanges = (w != curW ? 1 : 0) + (o != curO ? 1 : 0);
                    Search(depth + 1, scoreSoFar + pairScore, changesSoFar + pairChanges);
                    Release(o);
                    Release(w);
                }
                return;
            }

            // Leaf: pick best accessories given already-used item counts.
            var (ca1, ca2, ca3) = PickBestAccessories(
                currentSlots[EquipSlot.Accessory1], currentSlots[EquipSlot.Accessory2], currentSlots[EquipSlot.Accessory3],
                pool, accessoryCandidateIds, usedCounts);
            working[EquipSlot.Accessory1] = ca1;
            working[EquipSlot.Accessory2] = ca2;
            working[EquipSlot.Accessory3] = ca3;

            var totalScore = scoreSoFar + ScoreOf(ca1, pool) + ScoreOf(ca2, pool) + ScoreOf(ca3, pool);
            var totalChanges = changesSoFar
                + (ca1 != currentSlots[EquipSlot.Accessory1] ? 1 : 0)
                + (ca2 != currentSlots[EquipSlot.Accessory2] ? 1 : 0)
                + (ca3 != currentSlots[EquipSlot.Accessory3] ? 1 : 0);

            if (bestAssignment is null || IsBetterAssignment(totalScore, totalChanges, working, bestScore, bestChanges, bestAssignment, pool))
            {
                bestScore = totalScore;
                bestChanges = totalChanges;
                bestAssignment = new Dictionary<EquipSlot, ItemRef?>(working);
            }
        }

        Search(0, 0m, 0);

        if (bestAssignment is not null && !HasGlobalCountViolation(bestAssignment, pool))
            return bestAssignment;

        // Deterministic greedy fallback if state budget was exhausted before finding a valid assignment.
        return SolveGreedyFallback(currentSlots, pool, singleGroupSlots, weaponOffHandPairs, accessoryCandidateIds);
    }

    private static Dictionary<EquipSlot, ItemRef?> SolveGreedyFallback(
        Dictionary<EquipSlot, ItemRef?> currentSlots,
        Dictionary<int, CandidateItem> pool,
        (EquipSlot Slot, List<ItemRef?> Options)[] singleGroupSlots,
        List<(ItemRef? Weapon, ItemRef? OffHand)> weaponOffHandPairs,
        HashSet<int> accessoryCandidateIds)
    {
        var result = new Dictionary<EquipSlot, ItemRef?>(AllSlots.Length);
        var used = new Dictionary<int, int>();

        bool CanUse(ItemRef? item)
            => item is not { Id: > 0 } r || used.GetValueOrDefault(r.Id) < (pool.TryGetValue(r.Id, out var c) ? c.MaxUsable : 1);

        void Use(ItemRef? item)
        {
            if (item is { Id: > 0 } r) used[r.Id] = used.GetValueOrDefault(r.Id) + 1;
        }

        foreach (var (slot, options) in singleGroupSlots)
        {
            var picked = options.FirstOrDefault(CanUse);
            result[slot] = picked;
            Use(picked);
        }

        var chosenPair = weaponOffHandPairs.FirstOrDefault(p =>
        {
            if (p.Weapon is { Id: > 0 } w && p.OffHand is { Id: > 0 } o && w.Id == o.Id)
                return used.GetValueOrDefault(w.Id) + 2 <= (pool.TryGetValue(w.Id, out var c) ? c.MaxUsable : 1);
            return CanUse(p.Weapon) && CanUse(p.OffHand);
        });
        result[EquipSlot.Weapon] = chosenPair.Weapon;
        result[EquipSlot.OffHand] = chosenPair.OffHand;
        Use(chosenPair.Weapon);
        Use(chosenPair.OffHand);

        var (a1, a2, a3) = PickBestAccessories(
            currentSlots[EquipSlot.Accessory1], currentSlots[EquipSlot.Accessory2], currentSlots[EquipSlot.Accessory3],
            pool, accessoryCandidateIds, used);
        result[EquipSlot.Accessory1] = a1;
        result[EquipSlot.Accessory2] = a2;
        result[EquipSlot.Accessory3] = a3;
        return result;
    }

    private static List<ItemRef?> PruneSingleSlotOptions(
        List<ItemRef?> candidates,
        ItemRef? current,
        HashSet<int> contested,
        Dictionary<int, CandidateItem> pool)
    {
        // Keep all contested candidates plus the single best non-contested fallback.
        var contestedOpts = new List<ItemRef?>();
        var nonContestedOpts = new List<ItemRef?>();
        foreach (var opt in candidates)
        {
            if (opt is { Id: > 0 } r && contested.Contains(r.Id))
                contestedOpts.Add(opt);
            else
                nonContestedOpts.Add(opt);
        }

        var result = new List<ItemRef?>(contestedOpts.Count + 1);
        result.AddRange(contestedOpts);
        if (nonContestedOpts.Count > 0)
            result.Add(PickBestFromList(nonContestedOpts, current, pool));
        else if (!result.Contains(null))
            result.Add(null);

        result.Sort((a, b) => CompareSingleOptions(a, b, current, pool));
        return result;
    }

    private static List<(ItemRef? Weapon, ItemRef? OffHand)> BuildPrunedWeaponOffHandPairs(
        List<ItemRef?> weapon1HCandidates,
        List<ItemRef?> weapon2HCandidates,
        List<ItemRef?> offHandCandidates,
        ItemRef? currentWeapon,
        ItemRef? currentOffHand,
        HashSet<int> contested,
        Dictionary<int, CandidateItem> pool)
    {
        var pruned1H = PruneSingleSlotOptions(weapon1HCandidates, currentWeapon, contested, pool);
        var prunedOff = PruneSingleSlotOptions(offHandCandidates, currentOffHand, contested, pool);
        var pruned2H = weapon2HCandidates.Count > 0
            ? PruneSingleSlotOptions(weapon2HCandidates, currentWeapon, contested, pool)
                .Where(w => w.HasValue)
                .ToList()
            : new List<ItemRef?>();

        var pairs = new List<(ItemRef? Weapon, ItemRef? OffHand)>();
        foreach (var w in pruned1H)
        {
            foreach (var o in prunedOff)
            {
                if (w is { Id: > 0 } wr && o is { Id: > 0 } or && wr.Id == or.Id)
                {
                    var maxUsable = pool.TryGetValue(wr.Id, out var c) ? c.MaxUsable : 1;
                    if (maxUsable < 2) continue;
                }
                pairs.Add((w, o));
            }
        }
        foreach (var w2 in pruned2H)
            pairs.Add((w2, null));

        pairs.Sort((a, b) =>
        {
            var scoreA = ScoreOf(a.Weapon, pool) + ScoreOf(a.OffHand, pool);
            var scoreB = ScoreOf(b.Weapon, pool) + ScoreOf(b.OffHand, pool);
            if (scoreA != scoreB) return scoreB.CompareTo(scoreA);
            var chA = (a.Weapon != currentWeapon ? 1 : 0) + (a.OffHand != currentOffHand ? 1 : 0);
            var chB = (b.Weapon != currentWeapon ? 1 : 0) + (b.OffHand != currentOffHand ? 1 : 0);
            if (chA != chB) return chA.CompareTo(chB);
            var wCmp = CompareSingleOptions(a.Weapon, b.Weapon, currentWeapon, pool);
            return wCmp != 0 ? wCmp : CompareSingleOptions(a.OffHand, b.OffHand, currentOffHand, pool);
        });

        return pairs;
    }

    private static bool HasGlobalCountViolation(Dictionary<EquipSlot, ItemRef?> slots, Dictionary<int, CandidateItem> pool)
    {
        var counts = new Dictionary<int, int>();
        foreach (var item in slots.Values)
        {
            if (item is not { Id: > 0 } r) continue;
            var next = counts.GetValueOrDefault(r.Id) + 1;
            counts[r.Id] = next;
            var maxUsable = pool.TryGetValue(r.Id, out var cand) ? cand.MaxUsable : 1;
            if (next > maxUsable) return true;
        }
        return false;
    }

    private static bool IsBetterAssignment(
        decimal candScore, int candChanges, Dictionary<EquipSlot, ItemRef?> cand,
        decimal bestScore, int bestChanges, Dictionary<EquipSlot, ItemRef?> best,
        Dictionary<int, CandidateItem> pool)
    {
        if (candScore != bestScore) return candScore > bestScore;
        if (candChanges != bestChanges) return candChanges < bestChanges;

        foreach (var slot in AllSlots)
        {
            var cItem = cand[slot];
            var bItem = best[slot];
            if (cItem == bItem) continue;
            if (cItem is null) return false;
            if (bItem is null) return true;
            var cName = pool.TryGetValue(cItem.Value.Id, out var cc) ? cc.Name : "";
            var bName = pool.TryGetValue(bItem.Value.Id, out var bc) ? bc.Name : "";
            var cmp = string.Compare(cName, bName, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp < 0;
            return cItem.Value.Id < bItem.Value.Id;
        }

        return false;
    }

    private static int CompareSingleOptions(ItemRef? a, ItemRef? b, ItemRef? current, Dictionary<int, CandidateItem> pool)
    {
        if (a == b) return 0;
        var scoreA = ScoreOf(a, pool);
        var scoreB = ScoreOf(b, pool);
        if (scoreA != scoreB) return scoreB.CompareTo(scoreA);

        var aIsCur = a == current;
        var bIsCur = b == current;
        if (aIsCur != bIsCur) return aIsCur ? -1 : 1;

        if (a is null) return -1;
        if (b is null) return 1;

        var nameA = pool.TryGetValue(a.Value.Id, out var ca) ? ca.Name : "";
        var nameB = pool.TryGetValue(b.Value.Id, out var cb) ? cb.Name : "";
        var cmp = string.Compare(nameA, nameB, StringComparison.OrdinalIgnoreCase);
        return cmp != 0 ? cmp : a.Value.Id.CompareTo(b.Value.Id);
    }

    private static ItemRef? PickBestFromList(List<ItemRef?> candidates, ItemRef? current, Dictionary<int, CandidateItem> pool)
    {
        ItemRef? best = candidates[0];
        for (var i = 1; i < candidates.Count; i++)
        {
            if (CompareSingleOptions(candidates[i], best, current, pool) < 0)
                best = candidates[i];
        }
        return best;
    }

    private static (ItemRef? Weapon, ItemRef? OffHand) PickBestWeaponOffHandPair(
        List<ItemRef?> weapon1HCandidates,
        List<ItemRef?> weapon2HCandidates,
        List<ItemRef?> offHandCandidates,
        ItemRef? currentWeapon,
        ItemRef? currentOffHand,
        Dictionary<int, CandidateItem> pool)
    {
        var best1H = PickBestFromList(weapon1HCandidates, currentWeapon, pool);
        var bestOff = PickBestFromList(offHandCandidates, currentOffHand, pool);
        if (best1H is { Id: > 0 } w1 && bestOff is { Id: > 0 } o1 && w1.Id == o1.Id)
        {
            var maxUsable = pool.TryGetValue(w1.Id, out var c) ? c.MaxUsable : 1;
            if (maxUsable < 2)
            {
                var alt1H = PickBestFromList(weapon1HCandidates.Where(x => x != w1).ToList(), currentWeapon, pool);
                var altOff = PickBestFromList(offHandCandidates.Where(x => x != o1).ToList(), currentOffHand, pool);
                var scoreKeep1H = ScoreOf(w1, pool) + ScoreOf(altOff, pool);
                var scoreKeepOff = ScoreOf(alt1H, pool) + ScoreOf(o1, pool);
                if (scoreKeep1H >= scoreKeepOff)
                    bestOff = altOff;
                else
                    best1H = alt1H;
            }
        }

        var oneHandTotal = ScoreOf(best1H, pool) + ScoreOf(bestOff, pool);

        if (weapon2HCandidates.Count == 0)
            return (best1H, bestOff);

        var best2H = PickBestFromList(weapon2HCandidates, currentWeapon, pool);
        if (best2H is null)
            return (best1H, bestOff);

        var best2HScore = ScoreOf(best2H, pool);
        if (best2HScore > oneHandTotal)
            return (best2H, null);
        if (best2HScore < oneHandTotal)
            return (best1H, bestOff);

        var changes1H = (best1H != currentWeapon ? 1 : 0) + (bestOff != currentOffHand ? 1 : 0);
        var changes2H = (best2H != currentWeapon ? 1 : 0) + (currentOffHand is not null ? 1 : 0);
        if (changes2H < changes1H)
            return (best2H, null);
        if (changes1H < changes2H)
            return (best1H, bestOff);

        var best2HName = pool.TryGetValue(best2H.Value.Id, out var c2) ? c2.Name : "";
        var best1HName = best1H is { } b1 && pool.TryGetValue(b1.Id, out var c1) ? c1.Name : "";
        var cmp = string.Compare(best2HName, best1HName, StringComparison.OrdinalIgnoreCase);
        if (cmp < 0 || (cmp == 0 && best2H.Value.Id < (best1H?.Id ?? int.MaxValue)))
            return (best2H, null);

        return (best1H, bestOff);
    }

    private static (ItemRef? Acc1, ItemRef? Acc2, ItemRef? Acc3) PickBestAccessories(
        ItemRef? cur1,
        ItemRef? cur2,
        ItemRef? cur3,
        Dictionary<int, CandidateItem> pool,
        HashSet<int> candidateIds,
        Dictionary<int, int>? reservedCounts)
    {
        ItemRef?[] current = [cur1, cur2, cur3];
        var wornCounts = new Dictionary<int, int>();
        foreach (var worn in current)
            if (worn is { Id: > 0 } w)
                wornCounts[w.Id] = wornCounts.GetValueOrDefault(w.Id) + 1;

        var copies = new List<(int ItemId, decimal Score, bool AlreadyWornCopy, string Name)>();
        foreach (var id in candidateIds)
        {
            if (!pool.TryGetValue(id, out var cand)) continue;
            var alreadyUsed = reservedCounts?.GetValueOrDefault(id) ?? 0;
            var worn = wornCounts.GetValueOrDefault(id);
            var usableCap = cand.MeetsStats ? cand.MaxUsable : Math.Min(cand.MaxUsable, worn);
            var remainingAllowed = Math.Max(0, usableCap - alreadyUsed);
            var limit = Math.Min(3, remainingAllowed);
            if (limit <= 0) continue;

            for (var i = 0; i < limit; i++)
            {
                var isWornCopy = i < worn;
                if (cand.Score > 0m || (cand.Score == 0m && isWornCopy))
                    copies.Add((cand.ItemId, cand.Score, isWornCopy, cand.Name));
            }
        }

        var chosen = copies
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.AlreadyWornCopy)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.ItemId)
            .Take(3)
            .Select(c => (ItemRef?)c.ItemId)
            .ToList();

        // Assign chosen items to Accessory1..3 keeping already-worn items in their existing slots to minimize swaps.
        var assigned = new ItemRef?[3];
        var slotFixed = new bool[3];
        var remaining = new List<ItemRef>(chosen.Count);
        foreach (var item in chosen)
            if (item is { } id)
                remaining.Add(id);

        for (var i = 0; i < 3; i++)
        {
            if (current[i] is { } wornId)
            {
                var idx = remaining.IndexOf(wornId);
                if (idx >= 0)
                {
                    assigned[i] = wornId;
                    slotFixed[i] = true;
                    remaining.RemoveAt(idx);
                }
            }
        }

        for (var i = 0; i < 3; i++)
        {
            if (slotFixed[i]) continue;
            if (remaining.Count > 0)
            {
                assigned[i] = remaining[0];
                remaining.RemoveAt(0);
            }
            else
            {
                assigned[i] = null;
            }
        }

        return (assigned[0], assigned[1], assigned[2]);
    }

    private static IReadOnlyList<MaximizerStep> BuildOrderedSteps(
        Dictionary<EquipSlot, ItemRef?> currentSlots,
        Dictionary<EquipSlot, ItemRef?> proposedSlots,
        Dictionary<int, CandidateItem> pool,
        Dictionary<int, int> invCounts,
        Func<ItemRef?, string?> nameOf)
    {
        var steps = new List<MaximizerStep>();
        var unequippedSlots = new HashSet<EquipSlot>();

        // 1. Unequip every slot whose proposed item is null (e.g., OffHand before 2H weapon, or negative-scoring item).
        foreach (var slot in AllSlots)
        {
            if (currentSlots[slot] is not null && proposedSlots[slot] is null)
            {
                steps.Add(new MaximizerStep(MaximizerStepKind.Unequip, slot, currentSlots[slot], nameOf(currentSlots[slot])));
                unequippedSlots.Add(slot);
            }
        }

        // 2. If a slot is changing from item X to item Y, and X is needed in some other slot (either Single Equip
        //    or insufficient free copies in inventory), unequip the old slot first so X is freed before equipping.
        var neededToEquip = new Dictionary<int, int>();
        foreach (var slot in AllSlots)
        {
            var prop = proposedSlots[slot];
            if (prop is { Id: > 0 } p && currentSlots[slot] != prop)
                neededToEquip[p.Id] = neededToEquip.GetValueOrDefault(p.Id) + 1;
        }

        foreach (var slot in AllSlots)
        {
            if (unequippedSlots.Contains(slot)) continue;
            var cur = currentSlots[slot];
            var prop = proposedSlots[slot];
            if (cur is not { Id: > 0 } c || cur == prop) continue;
            if (!neededToEquip.TryGetValue(c.Id, out var needed) || needed <= 0) continue;

            var isSingleEquip = pool.TryGetValue(c.Id, out var cand) && cand.SingleEquip;
            var freeInInventory = invCounts.GetValueOrDefault(c.Id);
            if (isSingleEquip || freeInInventory < needed)
            {
                steps.Add(new MaximizerStep(MaximizerStepKind.Unequip, slot, cur, nameOf(cur)));
                unequippedSlots.Add(slot);
            }
        }

        // 3. Equip all changed non-null slots in canonical safe order (Weapon precedes OffHand).
        foreach (var slot in AllSlots)
        {
            var prop = proposedSlots[slot];
            if (prop is not null && currentSlots[slot] != prop)
                steps.Add(new MaximizerStep(MaximizerStepKind.Equip, slot, prop, nameOf(prop)));
        }

        VerifyOrderedSteps(currentSlots, proposedSlots, pool, invCounts, steps);
        return steps;
    }

    private static void VerifyOrderedSteps(
        Dictionary<EquipSlot, ItemRef?> currentSlots,
        Dictionary<EquipSlot, ItemRef?> proposedSlots,
        Dictionary<int, CandidateItem> pool,
        Dictionary<int, int> invCounts,
        IReadOnlyList<MaximizerStep> steps)
    {
        var simSlots = new Dictionary<EquipSlot, ItemRef?>(currentSlots);
        var simInv = new Dictionary<int, int>(invCounts);

        foreach (var step in steps)
        {
            if (step.Kind == MaximizerStepKind.Unequip)
            {
                if (simSlots[step.Slot] is { Id: > 0 } worn)
                {
                    simInv[worn.Id] = simInv.GetValueOrDefault(worn.Id) + 1;
                    simSlots[step.Slot] = null;
                }
                continue;
            }

            if (step.Item is not { Id: > 0 } item)
                throw new InvalidOperationException($"Maximizer step for {step.Slot} is missing an item ID.");

            var available = simInv.GetValueOrDefault(item.Id);
            if (available < 1)
                throw new InvalidOperationException(
                    $"Maximizer step invariant violated: equipping item #{item.Id} into {step.Slot} with 0 copies available in inventory.");

            if (pool.TryGetValue(item.Id, out var cand))
            {
                if (cand.SingleEquip && simSlots.Any(kv => kv.Key != step.Slot && kv.Value == item))
                    throw new InvalidOperationException(
                        $"Maximizer step invariant violated: Single Equip item #{item.Id} is already worn in another slot.");
                if (step.Slot == EquipSlot.Weapon && cand.IsTwoHanded && simSlots[EquipSlot.OffHand] is not null)
                    throw new InvalidOperationException(
                        $"Maximizer step invariant violated: 2-handed weapon #{item.Id} equipped while OffHand is occupied.");
            }

            if (step.Slot == EquipSlot.OffHand
                && simSlots[EquipSlot.Weapon] is { Id: > 0 } currentWep
                && pool.TryGetValue(currentWep.Id, out var wepCand)
                && wepCand.IsTwoHanded)
            {
                throw new InvalidOperationException(
                    $"Maximizer step invariant violated: OffHand item #{item.Id} equipped while 2-handed weapon #{currentWep.Id} is worn.");
            }

            simInv[item.Id] = available - 1;
            if (simSlots[step.Slot] is { Id: > 0 } displaced)
                simInv[displaced.Id] = simInv.GetValueOrDefault(displaced.Id) + 1;
            simSlots[step.Slot] = item;
        }

        foreach (var slot in AllSlots)
        {
            if (simSlots[slot] != proposedSlots[slot])
                throw new InvalidOperationException(
                    $"Maximizer step invariant violated: final slot {slot} is {simSlots[slot]?.Id} instead of {proposedSlots[slot]?.Id}.");
        }
    }

    private static decimal ScoreOf(ItemRef? item, Dictionary<int, CandidateItem> pool)
        => item is { Id: > 0 } r && pool.TryGetValue(r.Id, out var c) ? c.Score : 0m;

    private static bool HasPrimaryUse(MafiaItemRecord? item, string use)
        => item is not null && item.PrimaryUse.Any(u => string.Equals(u, use, StringComparison.OrdinalIgnoreCase));

    private static bool IsMultiHandedWeapon(string? weaponType)
        => !string.IsNullOrWhiteSpace(weaponType) && MultiHandedRegex().IsMatch(weaponType);

    private static bool MeetsStatRequirements(MafiaEquipmentRecord? equip, Status status)
    {
        if (equip is null || equip.RequirementValue is not { } req || req <= 0 || string.IsNullOrWhiteSpace(equip.RequirementStat))
            return true;

        return equip.RequirementStat.Trim().ToLowerInvariant() switch
        {
            "mus" or "muscle" => status.Muscle is { } mus && !status.BaseMuscleIsBuffedFallback && mus.Base >= req,
            "mys" or "mysticality" => status.Mysticality is { } mys && !status.BaseMysticalityIsBuffedFallback && mys.Base >= req,
            "mox" or "moxie" => status.Moxie is { } mox && !status.BaseMoxieIsBuffedFallback && mox.Base >= req,
            _ => true
        };
    }

    [GeneratedRegex(@"^\s*[2-9]-handed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MultiHandedRegex();

    // Expressions [...] and quoted strings "..." can contain commas; match them atomically.
    [GeneratedRegex("""(?:^|[,]\s*)(?<key>[^,:]+?)(?:\s*:\s*(?<value>\[[^\]]*\]|"[^"]*"|[^,]*))?(?=,|$)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex ModifierTermsRegex();

    private sealed record CandidateItem(
        int ItemId,
        string Name,
        MafiaItemRecord? MafiaItem,
        decimal Score,
        bool SingleEquip,
        bool GenericFamiliarEquip,
        IReadOnlyList<string> EquipsOn,
        bool IsTwoHanded,
        bool MeetsStats,
        int TotalOwned,
        int MaxUsable);

    private readonly record struct ItemModEvaluation(
        decimal Score,
        bool SingleEquip,
        bool GenericFamiliarEquip,
        IReadOnlyList<string> EquipsOn);

    private sealed class CatalogIndex
    {
        private readonly Dictionary<int, MafiaItemRecord> _itemsById = new();
        private readonly Dictionary<int, MafiaEquipmentRecord> _equipById = new();
        private readonly Dictionary<string, MafiaEquipmentRecord> _equipByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, List<MafiaModifierRecord>> _itemModifiersById = new();
        private readonly Dictionary<string, List<MafiaModifierRecord>> _itemModifiersByUnbracketedName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<(int? Id, MafiaModifierRecord Row)>> _itemModifiersByCleanName = new(StringComparer.OrdinalIgnoreCase);

        private CatalogIndex(KoLmafiaCatalog catalog)
        {
            foreach (var item in catalog.Items)
            {
                if (int.TryParse(item.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    _itemsById.TryAdd(id, item);
            }
            foreach (var eq in catalog.Equipment)
            {
                var (bracketId, cleanName) = ParseBracketedName(eq.Name);
                int? explicitId = !string.IsNullOrWhiteSpace(eq.ItemId)
                    && int.TryParse(eq.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : bracketId;
                if (explicitId is { } id && id > 0)
                    _equipById.TryAdd(id, eq);
                if (!string.IsNullOrWhiteSpace(cleanName))
                {
                    if (bracketId is null)
                        _equipByName[cleanName] = eq; // prefer unbracketed canonical entry if present
                    else
                        _equipByName.TryAdd(cleanName, eq);
                }
            }
            foreach (var mod in catalog.Modifiers)
            {
                if (!string.Equals(mod.Header, "Item", StringComparison.OrdinalIgnoreCase)) continue;
                var (bracketId, cleanName) = ParseBracketedName(mod.Description);
                if (bracketId is { } id && id > 0)
                {
                    if (!_itemModifiersById.TryGetValue(id, out var idList))
                        _itemModifiersById[id] = idList = new List<MafiaModifierRecord>();
                    idList.Add(mod);
                }
                else if (!string.IsNullOrWhiteSpace(cleanName))
                {
                    if (!_itemModifiersByUnbracketedName.TryGetValue(cleanName, out var nameList))
                        _itemModifiersByUnbracketedName[cleanName] = nameList = new List<MafiaModifierRecord>();
                    nameList.Add(mod);
                }
                if (!string.IsNullOrWhiteSpace(cleanName))
                {
                    if (!_itemModifiersByCleanName.TryGetValue(cleanName, out var allList))
                        _itemModifiersByCleanName[cleanName] = allList = new List<(int?, MafiaModifierRecord)>();
                    allList.Add((bracketId, mod));
                }
            }
        }

        public static CatalogIndex Build(KoLmafiaCatalog catalog) => new(catalog);

        public MafiaItemRecord? FindItem(int itemId) => _itemsById.TryGetValue(itemId, out var item) ? item : null;

        public MafiaEquipmentRecord? FindEquipment(int itemId, string itemName)
            => _equipById.TryGetValue(itemId, out var eq) ? eq
                : _equipByName.TryGetValue(Decode(itemName), out eq) ? eq : null;

        public ItemModEvaluation EvaluateModifiers(int itemId, string itemName, ModifierGoal goal)
        {
            var rows = FindModifierRows(itemId, itemName);
            var singleEquip = false;
            var generic = false;
            var score = 0m;
            List<string>? equipsOn = null;

            foreach (var row in rows)
            foreach (var column in row.Extras)
            foreach (Match term in ModifierTermsRegex().Matches(column))
            {
                var key = term.Groups["key"].Value.Trim();
                if (key.Length == 0) continue;

                if (string.Equals(key, "Single Equip", StringComparison.OrdinalIgnoreCase))
                {
                    singleEquip = true;
                    continue;
                }
                if (string.Equals(key, "Generic", StringComparison.OrdinalIgnoreCase))
                {
                    generic = true;
                    continue;
                }
                if (string.Equals(key, "Equips On", StringComparison.OrdinalIgnoreCase))
                {
                    var rawSpecies = term.Groups["value"].Value.Trim().Trim('"');
                    if (!string.IsNullOrWhiteSpace(rawSpecies))
                    {
                        equipsOn ??= new List<string>();
                        foreach (var part in rawSpecies.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var decodedSpecies = Decode(part);
                            if (decodedSpecies.Length > 0 && !equipsOn.Contains(decodedSpecies, StringComparer.OrdinalIgnoreCase))
                                equipsOn.Add(decodedSpecies);
                        }
                    }
                    continue;
                }

                var weight = ModifierWeightForGoal(key, goal);
                if (weight == 0m) continue;

                var valueText = term.Groups["value"].Value.Trim();
                if (decimal.TryParse(valueText, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var number))
                {
                    score += number * weight;
                }
            }

            return new ItemModEvaluation(score, singleEquip, generic, (IReadOnlyList<string>?)equipsOn ?? Array.Empty<string>());
        }

        private IReadOnlyList<MafiaModifierRecord> FindModifierRows(int itemId, string itemName)
        {
            if (_itemModifiersById.TryGetValue(itemId, out var idRows))
                return idRows;
            var clean = Decode(itemName);
            if (_itemModifiersByUnbracketedName.TryGetValue(clean, out var unbracketedRows))
                return unbracketedRows;
            // Fallback to clean name only if all bracketed rows for this name share a single unambiguous ID (or none).
            if (_itemModifiersByCleanName.TryGetValue(clean, out var allRows))
            {
                var distinctIds = allRows.Where(r => r.Id.HasValue).Select(r => r.Id!.Value).Distinct().ToArray();
                if (distinctIds.Length <= 1)
                    return allRows.Select(r => r.Row).ToArray();
            }
            return Array.Empty<MafiaModifierRecord>();
        }

        private static (int? BracketId, string CleanName) ParseBracketedName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return (null, string.Empty);
            var decoded = Decode(raw);
            if (decoded.Length >= 3 && decoded[0] == '[')
            {
                var close = decoded.IndexOf(']');
                if (close > 1)
                {
                    var idSpan = decoded.AsSpan(1, close - 1);
                    if (int.TryParse(idSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                        return (id, decoded[(close + 1)..].Trim());
                }
            }
            return (null, decoded);
        }

        private static decimal ModifierWeightForGoal(string key, ModifierGoal goal) => goal switch
        {
            ModifierGoal.ItemDrop => EqualsKey(key, "Item Drop") ? 1m : 0m,
            ModifierGoal.MeatDrop => EqualsKey(key, "Meat Drop") ? 1m : 0m,
            ModifierGoal.Adventures => EqualsKey(key, "Adventures") ? 1m : 0m,
            ModifierGoal.MonsterLevel => EqualsKey(key, "Monster Level") ? 1m : 0m,
            ModifierGoal.Initiative => EqualsKey(key, "Initiative") ? 1m : 0m,
            ModifierGoal.HotResistance => EqualsKey(key, "Hot Resistance") || EqualsKey(key, "All Resistance") ? 1m : 0m,
            ModifierGoal.ColdResistance => EqualsKey(key, "Cold Resistance") || EqualsKey(key, "All Resistance") ? 1m : 0m,
            ModifierGoal.SpookyResistance => EqualsKey(key, "Spooky Resistance") || EqualsKey(key, "All Resistance") ? 1m : 0m,
            ModifierGoal.StenchResistance => EqualsKey(key, "Stench Resistance") || EqualsKey(key, "All Resistance") ? 1m : 0m,
            ModifierGoal.SleazeResistance => EqualsKey(key, "Sleaze Resistance") || EqualsKey(key, "All Resistance") ? 1m : 0m,
            ModifierGoal.AllResistance => EqualsKey(key, "All Resistance") ? 5m
                : ElementalResistanceKeys.Any(k => EqualsKey(key, k)) ? 1m : 0m,
            _ => 0m
        };

        private static bool EqualsKey(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        public static string Decode(string value)
            => value.Contains('&') ? WebUtility.HtmlDecode(value).Trim() : value.Trim();
    }
}
