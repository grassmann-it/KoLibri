using System.Globalization;
using System.Net;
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
/// current <see cref="Equipment"/> and <see cref="Inventory"/>. Enforces Torso Awaregness, 2-handed weapons,
/// Single Equip limits, owned quantities, base-stat requirements and safe unequip-before-equip ordering.
/// </summary>
public static partial class ModifierMaximizer
{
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

        var index = CatalogIndex.Build(catalog);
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
            var modSummary = index.EvaluateModifiers(itemName, goal);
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
                IsTwoHanded: isTwoHanded,
                MeetsStats: meetsStats,
                TotalOwned: totalOwned,
                MaxUsable: maxUsable);
        }

        var proposedSlots = new Dictionary<EquipSlot, ItemRef?>(currentSlots);

        // Simple independent slots: Hat, Back, Pants.
        proposedSlots[EquipSlot.Hat] = PickBestSingleSlot(EquipSlot.Hat, "hat", currentSlots[EquipSlot.Hat], pool);
        proposedSlots[EquipSlot.Back] = PickBestSingleSlot(EquipSlot.Back, "container", currentSlots[EquipSlot.Back], pool);
        proposedSlots[EquipSlot.Pants] = PickBestSingleSlot(EquipSlot.Pants, "pants", currentSlots[EquipSlot.Pants], pool);

        // Shirt slot: only optimize if already wearing a shirt OR character knows Torso Awaregness / Best Dressed.
        var skills = knownSkills ?? status.Skills;
        var canWearShirt = currentSlots[EquipSlot.Shirt] is not null
            || (skills is not null && skills.Any(s =>
                string.Equals(s?.Trim(), "Torso Awaregness", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s?.Trim(), "Best Dressed", StringComparison.OrdinalIgnoreCase)));
        if (canWearShirt)
            proposedSlots[EquipSlot.Shirt] = PickBestSingleSlot(EquipSlot.Shirt, "shirt", currentSlots[EquipSlot.Shirt], pool);

        // Weapon + OffHand joint optimization (2H weapon forbids OffHand).
        var (bestWeapon, bestOffHand) = PickBestWeaponAndOffHand(
            currentSlots[EquipSlot.Weapon], currentSlots[EquipSlot.OffHand], pool);
        proposedSlots[EquipSlot.Weapon] = bestWeapon;
        proposedSlots[EquipSlot.OffHand] = bestOffHand;

        // Accessories (3 slots, respecting owned counts and Single Equip, minimizing swaps).
        var (acc1, acc2, acc3) = PickBestAccessories(
            currentSlots[EquipSlot.Accessory1],
            currentSlots[EquipSlot.Accessory2],
            currentSlots[EquipSlot.Accessory3],
            pool);
        proposedSlots[EquipSlot.Accessory1] = acc1;
        proposedSlots[EquipSlot.Accessory2] = acc2;
        proposedSlots[EquipSlot.Accessory3] = acc3;

        // Familiar slot: only when an active familiar is equipped (FamiliarId > 0).
        if (status.FamiliarId is > 0)
            proposedSlots[EquipSlot.Familiar] = PickBestFamiliarSlot(currentSlots[EquipSlot.Familiar], pool);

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

    private static ItemRef? PickBestSingleSlot(
        EquipSlot slot,
        string primaryUseKind,
        ItemRef? current,
        Dictionary<int, CandidateItem> pool)
    {
        var currentId = current?.Id;
        var currentScore = currentId is { } cid && pool.TryGetValue(cid, out var curCand) ? curCand.Score : 0m;

        // Start with either keeping current (if score >= 0) or unequipping (null, score 0) if current is negative.
        ItemRef? bestItem = currentScore < 0m ? null : current;
        var bestScore = bestItem is null ? 0m : currentScore;
        string? bestName = bestItem is { } b && pool.TryGetValue(b.Id, out var bc) ? bc.Name : null;

        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats) continue;
            if (!HasPrimaryUse(cand.MafiaItem, primaryUseKind)) continue;

            if (IsBetterSingleChoice(cand.Score, cand.ItemId == currentId, cand.Name, cand.ItemId,
                    bestScore, bestItem?.Id == currentId, bestName, bestItem?.Id))
            {
                bestItem = cand.ItemId;
                bestScore = cand.Score;
                bestName = cand.Name;
            }
        }

        return bestItem;
    }

    private static ItemRef? PickBestFamiliarSlot(ItemRef? current, Dictionary<int, CandidateItem> pool)
    {
        var currentId = current?.Id;
        var currentScore = currentId is { } cid && pool.TryGetValue(cid, out var curCand) ? curCand.Score : 0m;

        ItemRef? bestItem = currentScore < 0m ? null : current;
        var bestScore = bestItem is null ? 0m : currentScore;
        string? bestName = bestItem is { } b && pool.TryGetValue(b.Id, out var bc) ? bc.Name : null;

        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats) continue;
            if (!HasPrimaryUse(cand.MafiaItem, "familiar")) continue;
            // Only propose generic familiar items or an item already equipped on this active familiar.
            if (!cand.GenericFamiliarEquip && cand.ItemId != currentId) continue;

            if (IsBetterSingleChoice(cand.Score, cand.ItemId == currentId, cand.Name, cand.ItemId,
                    bestScore, bestItem?.Id == currentId, bestName, bestItem?.Id))
            {
                bestItem = cand.ItemId;
                bestScore = cand.Score;
                bestName = cand.Name;
            }
        }

        return bestItem;
    }

    private static (ItemRef? Weapon, ItemRef? OffHand) PickBestWeaponAndOffHand(
        ItemRef? currentWeapon,
        ItemRef? currentOffHand,
        Dictionary<int, CandidateItem> pool)
    {
        var curWeaponId = currentWeapon?.Id;
        var curOffHandId = currentOffHand?.Id;
        var curWeaponIs2H = curWeaponId is { } cwid && pool.TryGetValue(cwid, out var curWepCand) && curWepCand.IsTwoHanded;

        // 1. Best 1-handed weapon (or null). If current weapon is 1H and non-negative, include it as baseline.
        ItemRef? best1H = null;
        var best1HScore = 0m;
        string? best1HName = null;
        if (curWeaponId is { } cw1 && !curWeaponIs2H && pool.TryGetValue(cw1, out var cw1Cand) && cw1Cand.Score >= 0m)
        {
            best1H = cw1;
            best1HScore = cw1Cand.Score;
            best1HName = cw1Cand.Name;
        }
        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats || cand.IsTwoHanded) continue;
            if (!HasPrimaryUse(cand.MafiaItem, "weapon")) continue;
            if (IsBetterSingleChoice(cand.Score, cand.ItemId == curWeaponId, cand.Name, cand.ItemId,
                    best1HScore, best1H?.Id == curWeaponId, best1HName, best1H?.Id))
            {
                best1H = cand.ItemId;
                best1HScore = cand.Score;
                best1HName = cand.Name;
            }
        }

        // 2. Best OffHand (or null).
        var bestOff = PickBestSingleSlot(EquipSlot.OffHand, "offhand", currentOffHand, pool);
        var bestOffScore = bestOff is { Id: > 0 } bo && pool.TryGetValue(bo.Id, out var boCand) ? boCand.Score : 0m;
        var oneHandTotal = best1HScore + bestOffScore;

        // 3. Best 2-handed weapon (OffHand forced to null).
        ItemRef? best2H = null;
        var best2HScore = decimal.MinValue;
        string? best2HName = null;
        if (curWeaponId is { } cw2 && curWeaponIs2H && pool.TryGetValue(cw2, out var cw2Cand))
        {
            best2H = cw2;
            best2HScore = cw2Cand.Score;
            best2HName = cw2Cand.Name;
        }
        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats || !cand.IsTwoHanded) continue;
            if (!HasPrimaryUse(cand.MafiaItem, "weapon")) continue;
            if (best2H is null
                || IsBetterSingleChoice(cand.Score, cand.ItemId == curWeaponId, cand.Name, cand.ItemId,
                    best2HScore, best2H?.Id == curWeaponId, best2HName, best2H?.Id))
            {
                best2H = cand.ItemId;
                best2HScore = cand.Score;
                best2HName = cand.Name;
            }
        }

        if (best2H is null)
            return (best1H, bestOff);

        if (best2HScore > oneHandTotal)
            return (best2H, null);

        if (best2HScore < oneHandTotal)
            return (best1H, bestOff);

        // Tie-break: prefer fewer slot changes compared to current loadout, then deterministic name/ID.
        var changes1H = (best1H != currentWeapon ? 1 : 0) + (bestOff != currentOffHand ? 1 : 0);
        var changes2H = (best2H != currentWeapon ? 1 : 0) + (currentOffHand is not null ? 1 : 0);
        if (changes2H < changes1H)
            return (best2H, null);
        if (changes1H < changes2H)
            return (best1H, bestOff);

        var cmp = string.Compare(best2HName ?? "", best1HName ?? "", StringComparison.OrdinalIgnoreCase);
        if (cmp < 0 || (cmp == 0 && best2H.Value.Id < (best1H?.Id ?? int.MaxValue)))
            return (best2H, null);

        return (best1H, bestOff);
    }

    private static (ItemRef? Acc1, ItemRef? Acc2, ItemRef? Acc3) PickBestAccessories(
        ItemRef? cur1,
        ItemRef? cur2,
        ItemRef? cur3,
        Dictionary<int, CandidateItem> pool)
    {
        ItemRef?[] current = [cur1, cur2, cur3];
        var wornCounts = new Dictionary<int, int>();
        foreach (var worn in current)
            if (worn is { Id: > 0 } w)
                wornCounts[w.Id] = wornCounts.GetValueOrDefault(w.Id) + 1;

        // Expand each eligible accessory into individual usable copies (capped at 3 and MaxUsable).
        var copies = new List<(int ItemId, decimal Score, bool AlreadyWornCopy, string Name)>();
        foreach (var cand in pool.Values)
        {
            if (cand.MaxUsable <= 0 || !cand.MeetsStats) continue;
            if (!HasPrimaryUse(cand.MafiaItem, "accessory")) continue;

            var limit = Math.Min(3, cand.MaxUsable);
            var worn = wornCounts.GetValueOrDefault(cand.ItemId);
            for (var i = 0; i < limit; i++)
            {
                var isWornCopy = i < worn;
                // Only consider items with positive score, or zero-score copies that are already worn (avoid unequipping harmless gear).
                if (cand.Score > 0m || (cand.Score == 0m && isWornCopy))
                    copies.Add((cand.ItemId, cand.Score, isWornCopy, cand.Name));
            }
        }

        // Also preserve unknown currently-worn accessories with score 0 if nothing positive beats them.
        foreach (var worn in current)
        {
            if (worn is { Id: > 0 } w && pool.TryGetValue(w.Id, out var c) && c.MafiaItem is null && c.Score == 0m)
                copies.Add((w.Id, 0m, true, c.Name));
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

        return steps;
    }

    private static bool IsBetterSingleChoice(
        decimal candScore, bool candIsCurrent, string candName, int candId,
        decimal bestScore, bool bestIsCurrent, string? bestName, int? bestId)
    {
        if (candScore > bestScore) return true;
        if (candScore < bestScore) return false;

        // Equal score: strongly prefer keeping the currently worn item to prevent churn.
        if (candIsCurrent && !bestIsCurrent) return true;
        if (!candIsCurrent && bestIsCurrent) return false;

        // Equal score when neither is worn: prefer null (no-op) over equipping a 0-score item if best is null.
        if (bestId is null) return false;

        var cmp = string.Compare(candName, bestName ?? "", StringComparison.OrdinalIgnoreCase);
        if (cmp != 0) return cmp < 0;
        return candId < bestId.Value;
    }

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
            "mus" or "muscle" => status.Muscle is null || status.Muscle.Value.Base >= req,
            "mys" or "mysticality" => status.Mysticality is null || status.Mysticality.Value.Base >= req,
            "mox" or "moxie" => status.Moxie is null || status.Moxie.Value.Base >= req,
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
        bool IsTwoHanded,
        bool MeetsStats,
        int TotalOwned,
        int MaxUsable);

    private readonly record struct ItemModEvaluation(decimal Score, bool SingleEquip, bool GenericFamiliarEquip);

    private sealed class CatalogIndex
    {
        private readonly Dictionary<int, MafiaItemRecord> _itemsById = new();
        private readonly Dictionary<int, MafiaEquipmentRecord> _equipById = new();
        private readonly Dictionary<string, MafiaEquipmentRecord> _equipByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly ILookup<string, MafiaModifierRecord> _itemModifiers;

        private CatalogIndex(KoLmafiaCatalog catalog)
        {
            foreach (var item in catalog.Items)
            {
                if (int.TryParse(item.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    _itemsById.TryAdd(id, item);
            }
            foreach (var eq in catalog.Equipment)
            {
                if (!string.IsNullOrWhiteSpace(eq.ItemId)
                    && int.TryParse(eq.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    _equipById.TryAdd(id, eq);
                if (!string.IsNullOrWhiteSpace(eq.Name))
                    _equipByName.TryAdd(Decode(eq.Name), eq);
            }
            _itemModifiers = catalog.Modifiers
                .Where(m => string.Equals(m.Header, "Item", StringComparison.OrdinalIgnoreCase))
                .ToLookup(m => Decode(m.Description), StringComparer.OrdinalIgnoreCase);
        }

        public static CatalogIndex Build(KoLmafiaCatalog catalog) => new(catalog);

        public MafiaItemRecord? FindItem(int itemId) => _itemsById.TryGetValue(itemId, out var item) ? item : null;

        public MafiaEquipmentRecord? FindEquipment(int itemId, string itemName)
            => _equipById.TryGetValue(itemId, out var eq) ? eq
                : _equipByName.TryGetValue(Decode(itemName), out eq) ? eq : null;

        public ItemModEvaluation EvaluateModifiers(string itemName, ModifierGoal goal)
        {
            var singleEquip = false;
            var generic = false;
            var score = 0m;

            foreach (var row in _itemModifiers[Decode(itemName)])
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

                var weight = ModifierWeightForGoal(key, goal);
                if (weight == 0m) continue;

                var valueText = term.Groups["value"].Value.Trim();
                if (decimal.TryParse(valueText, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var number))
                {
                    score += number * weight;
                }
            }

            return new ItemModEvaluation(score, singleEquip, generic);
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

        private static string Decode(string value)
            => value.Contains('&') ? WebUtility.HtmlDecode(value).Trim() : value.Trim();
    }
}
