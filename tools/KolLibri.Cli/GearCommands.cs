using System.Collections.Concurrent;
using System.Globalization;
using KoLibri;
using KoLibri.Extras;

internal static partial class KolibriCli
{
    private static readonly ConcurrentDictionary<string, KoLmafiaCatalog> GearCatalogs = new(StringComparer.Ordinal);

    internal static void PrintGearHelp(TextWriter w)
    {
        w.WriteLine("  equip --role R (--item ID_OR_NAME [--slot SLOT] | --unequip SLOT) [--execute]   equip or unequip gear (preview without --execute; SLOT: hat|back|shirt|weapon|offhand|pants|acc1|acc2|acc3|familiar; accessories pick a free slot if omitted)");
        w.WriteLine("  outfit --role R (--list | --wear NAME_OR_ID | --save NAME) [--execute]         list, wear (incl. custom ID < 0) or save outfits");
        w.WriteLine("  familiar --role R (--list | --use NAME_OR_ID | --equip ITEM | --unequip) [--execute]   terrarium & familiar gear");
        w.WriteLine("  use --role R --item ID_OR_NAME [--qty N] [--execute]                           use an inventory item (preview without --execute)");
        w.WriteLine("  maximize --role R --goal GOAL [--execute]                                      optimize loadout (+item/+meat/+adventures/+ml/+init/hot..all res)");
    }

    /// <summary>equip --role R (--item ID_OR_NAME [--slot SLOT] | --unequip SLOT) [--execute]</summary>
    internal static async Task<int> EquipCommandAsync(string[] args)
    {
        StrictOptions.Only(args, new[] { "--role", "--item", "--slot", "--unequip" }, new[] { "--execute" });
        var role = StrictOptions.Role(args);
        var itemArg = StrictOptions.Value(args, "--item");
        var slotArg = StrictOptions.Value(args, "--slot");
        var unequipArg = StrictOptions.Value(args, "--unequip");
        var execute = HasFlag(args, "--execute");

        if (itemArg is not null && unequipArg is not null)
            throw new ArgumentException("Pass either --item or --unequip, not both.");
        if (itemArg is null && unequipArg is null)
            throw new ArgumentException("Either --item ID_OR_NAME or --unequip SLOT is required.");

        if (unequipArg is not null)
        {
            if (slotArg is not null)
                throw new ArgumentException("Do not combine --slot with --unequip.");
            var unequipSlot = ParseEquipSlot(unequipArg);
            if (!execute)
            {
                WriteJson(new
                {
                    command = "equip",
                    previewOnly = true,
                    executed = false,
                    role = role.ToString(),
                    action = "unequip",
                    slot = unequipSlot.ToString(),
                    note = "Preview only. Add --execute to unequip."
                });
                return 0;
            }
            var (client, session) = await OpenForActionAsync(role);
            await using var _ = client;
            await using var __ = session;
            var result = await session.Character.UnequipAsync(unequipSlot);
            var problem = result.Status == ActionStatus.Done ? null : result.Rejection ?? $"Unequip did not succeed ({result.Status}).";
            WriteJson(new
            {
                command = "equip",
                executed = true,
                role = role.ToString(),
                action = "unequip",
                slot = unequipSlot.ToString(),
                status = result.Status.ToString(),
                completed = result.Completed,
                problem,
                rejection = result.Rejection
            });
            return result.Status == ActionStatus.Done ? 0 : 3;
        }

        // Equip path
        await using var lookupClient = CreateClient();
        var catalog = LoadGearCatalog(lookupClient.Options.DataDirectory);
        var (itemId, itemName, inferredSlot, allowedSlots, foundInCatalog) = ResolveItemArg(itemArg!, catalog, lookupClient.Data);
        var targetSlot = slotArg is not null ? ParseEquipSlot(slotArg) : inferredSlot
            ?? throw new ArgumentException($"Slot for item #{itemId} ({itemName}) is unknown; pass --slot explicitly.");
        ValidateSlotCompatibility(itemId, itemName, targetSlot, allowedSlots, foundInCatalog);

        if (!execute)
        {
            var note = slotArg is null && targetSlot == EquipSlot.Accessory1
                ? "Preview only. Add --execute to equip (picks a free accessory slot if available, or pass --slot acc1|acc2|acc3)."
                : "Preview only. Add --execute to equip.";
            WriteJson(new
            {
                command = "equip",
                previewOnly = true,
                executed = false,
                role = role.ToString(),
                action = "equip",
                itemId,
                itemName,
                slot = targetSlot.ToString(),
                note
            });
            return 0;
        }

        var (actionClient, actionSession) = await OpenForActionAsync(role);
        await using var __c = actionClient;
        await using var __s = actionSession;
        var (equipResult, actualSlot) = await actionSession.Character.EquipWithSlotAsync(itemId, slotArg is not null ? targetSlot : null);
        var equipProblem = equipResult.Status == ActionStatus.Done ? null : equipResult.Rejection ?? $"Equip did not succeed ({equipResult.Status}).";
        WriteJson(new
        {
            command = "equip",
            executed = true,
            role = role.ToString(),
            action = "equip",
            itemId,
            itemName,
            slot = actualSlot.ToString(),
            status = equipResult.Status.ToString(),
            completed = equipResult.Completed,
            problem = equipProblem,
            rejection = equipResult.Rejection
        });
        return equipResult.Status == ActionStatus.Done ? 0 : 3;
    }

    /// <summary>outfit --role R (--list | --wear NAME_OR_ID | --save NAME) [--execute]</summary>
    internal static async Task<int> OutfitCommandAsync(string[] args)
    {
        StrictOptions.Only(args, new[] { "--role", "--wear", "--save" }, new[] { "--list", "--execute" });
        var role = StrictOptions.Role(args);
        var list = HasFlag(args, "--list");
        var wearArg = StrictOptions.Value(args, "--wear");
        var saveArg = StrictOptions.Value(args, "--save");
        var execute = HasFlag(args, "--execute");

        var modeCount = (list ? 1 : 0) + (wearArg is not null ? 1 : 0) + (saveArg is not null ? 1 : 0);
        if (modeCount != 1)
            throw new ArgumentException("Specify exactly one of --list, --wear NAME_OR_ID, or --save NAME.");

        if (list)
        {
            if (execute)
                throw new ArgumentException("--list is read-only and cannot be combined with --execute.");
            var (client, session) = await OpenReadOnlyNoReconnectAsync(role);
            await using var _ = client;
            await using var __ = session;
            var outfits = await session.Character.GetOutfitsAsync();
            WriteJson(new
            {
                command = "outfit",
                action = "list",
                readOnly = true,
                role = role.ToString(),
                outfits = outfits.Select(o => new { outfitId = o.OutfitId, name = o.Name, isCustom = o.IsCustom }).ToArray()
            });
            return 0;
        }

        if (saveArg is not null)
        {
            var name = saveArg.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("--save requires a non-empty outfit name.");
            if (!execute)
            {
                WriteJson(new
                {
                    command = "outfit",
                    previewOnly = true,
                    executed = false,
                    role = role.ToString(),
                    action = "save",
                    name,
                    note = "Preview only. Add --execute to save the current outfit."
                });
                return 0;
            }
            var (client, session) = await OpenForActionAsync(role);
            await using var _ = client;
            await using var __ = session;
            var result = await session.Character.SaveOutfitAsync(name);
            WriteJson(new
            {
                command = "outfit",
                executed = true,
                role = role.ToString(),
                action = "save",
                name,
                status = result.Status.ToString(),
                completed = result.Completed,
                rejection = result.Rejection
            });
            return result.Status == ActionStatus.Done ? 0 : 3;
        }

        // --wear NAME_OR_ID
        var wearTrimmed = wearArg!.Trim();
        if (int.TryParse(wearTrimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var numericId))
        {
            if (numericId == 0)
                throw new ArgumentException("Outfit ID cannot be 0 (use positive IDs for standard outfits or negative IDs for custom outfits).");
            if (!execute)
            {
                WriteJson(new
                {
                    command = "outfit",
                    previewOnly = true,
                    executed = false,
                    role = role.ToString(),
                    action = "wear",
                    outfitId = numericId,
                    isCustom = numericId < 0,
                    note = "Preview only. Add --execute to wear this outfit."
                });
                return 0;
            }
            var (client, session) = await OpenForActionAsync(role);
            await using var _ = client;
            await using var __ = session;
            var result = await session.Character.WearOutfitAsync(numericId);
            WriteJson(new
            {
                command = "outfit",
                executed = true,
                role = role.ToString(),
                action = "wear",
                outfitId = numericId,
                isCustom = numericId < 0,
                status = result.Status.ToString(),
                completed = result.Completed,
                rejection = result.Rejection
            });
            return result.Status == ActionStatus.Done ? 0 : 3;
        }

        // Resolve outfit by name from live read-only outfit list.
        if (!execute)
        {
            var (client, session) = await OpenReadOnlyNoReconnectAsync(role);
            await using var _ = client;
            await using var __ = session;
            var outfits = await session.Character.GetOutfitsAsync();
            var matched = ResolveOutfitByName(outfits, wearTrimmed);
            WriteJson(new
            {
                command = "outfit",
                previewOnly = true,
                executed = false,
                readOnly = true,
                role = role.ToString(),
                action = "wear",
                outfitId = matched.OutfitId,
                name = matched.Name,
                isCustom = matched.IsCustom,
                note = "Preview only. Add --execute to wear this outfit."
            });
            return 0;
        }

        var (execClient, execSession) = await OpenForActionAsync(role);
        await using var __ec = execClient;
        await using var __es = execSession;
        var available = await execSession.Character.GetOutfitsAsync();
        var targetOutfit = ResolveOutfitByName(available, wearTrimmed);
        var wearResult = await execSession.Character.WearOutfitAsync(targetOutfit.OutfitId);
        WriteJson(new
        {
            command = "outfit",
            executed = true,
            role = role.ToString(),
            action = "wear",
            outfitId = targetOutfit.OutfitId,
            name = targetOutfit.Name,
            isCustom = targetOutfit.IsCustom,
            status = wearResult.Status.ToString(),
            completed = wearResult.Completed,
            rejection = wearResult.Rejection
        });
        return wearResult.Status == ActionStatus.Done ? 0 : 3;
    }

    /// <summary>familiar --role R (--list | --use NAME_OR_ID | --equip ITEM_ID_OR_NAME | --unequip) [--execute]</summary>
    internal static async Task<int> FamiliarCommandAsync(string[] args)
    {
        StrictOptions.Only(args, new[] { "--role", "--use", "--equip" }, new[] { "--list", "--unequip", "--execute" });
        var role = StrictOptions.Role(args);
        var list = HasFlag(args, "--list");
        var useArg = StrictOptions.Value(args, "--use");
        var equipArg = StrictOptions.Value(args, "--equip");
        var unequip = HasFlag(args, "--unequip");
        var execute = HasFlag(args, "--execute");

        var modeCount = (list ? 1 : 0) + (useArg is not null ? 1 : 0) + (equipArg is not null ? 1 : 0) + (unequip ? 1 : 0);
        if (modeCount != 1)
            throw new ArgumentException("Specify exactly one of --list, --use NAME_OR_ID, --equip ITEM_ID_OR_NAME, or --unequip.");

        if (list)
        {
            if (execute)
                throw new ArgumentException("--list is read-only and cannot be combined with --execute.");
            var (client, session) = await OpenReadOnlyNoReconnectAsync(role);
            await using var _ = client;
            await using var __ = session;
            var familiars = await session.Character.GetFamiliarsAsync();
            WriteJson(new
            {
                command = "familiar",
                action = "list",
                readOnly = true,
                role = role.ToString(),
                familiars = familiars.Select(f => new
                {
                    familiarId = f.FamiliarId,
                    species = f.Species,
                    customName = f.CustomName,
                    weight = f.Weight,
                    equippedItemId = f.EquippedItemId,
                    equippedItemName = f.EquippedItemName,
                    isActive = f.IsActive
                }).ToArray()
            });
            return 0;
        }

        if (unequip)
        {
            if (!execute)
            {
                WriteJson(new
                {
                    command = "familiar",
                    previewOnly = true,
                    executed = false,
                    role = role.ToString(),
                    action = "unequip",
                    note = "Preview only. Add --execute to unequip the active familiar's item."
                });
                return 0;
            }
            var (client, session) = await OpenForActionAsync(role);
            await using var _ = client;
            await using var __ = session;
            var result = await session.Character.UnequipAsync(EquipSlot.Familiar);
            WriteJson(new
            {
                command = "familiar",
                executed = true,
                role = role.ToString(),
                action = "unequip",
                status = result.Status.ToString(),
                completed = result.Completed,
                rejection = result.Rejection
            });
            return result.Status == ActionStatus.Done ? 0 : 3;
        }

        if (equipArg is not null)
        {
            await using var lookupClient = CreateClient();
            var catalog = LoadGearCatalog(lookupClient.Options.DataDirectory);
            var (itemId, itemName, _, allowedSlots, foundInCatalog) = ResolveItemArg(equipArg, catalog, lookupClient.Data);
            ValidateSlotCompatibility(itemId, itemName, EquipSlot.Familiar, allowedSlots, foundInCatalog);
            if (!execute)
            {
                WriteJson(new
                {
                    command = "familiar",
                    previewOnly = true,
                    executed = false,
                    role = role.ToString(),
                    action = "equip",
                    itemId,
                    itemName,
                    note = "Preview only. Add --execute to equip this item on the active familiar."
                });
                return 0;
            }
            var (client, session) = await OpenForActionAsync(role);
            await using var _ = client;
            await using var __ = session;
            var result = await session.Character.EquipAsync(itemId, EquipSlot.Familiar);
            WriteJson(new
            {
                command = "familiar",
                executed = true,
                role = role.ToString(),
                action = "equip",
                itemId,
                itemName,
                status = result.Status.ToString(),
                completed = result.Completed,
                rejection = result.Rejection
            });
            return result.Status == ActionStatus.Done ? 0 : 3;
        }

        // --use NAME_OR_ID
        var useTrimmed = useArg!.Trim();
        if (int.TryParse(useTrimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericFamId))
        {
            if (numericFamId <= 0)
                throw new ArgumentException("Familiar ID must be positive.");
            if (!execute)
            {
                WriteJson(new
                {
                    command = "familiar",
                    previewOnly = true,
                    executed = false,
                    role = role.ToString(),
                    action = "use",
                    familiarId = numericFamId,
                    note = "Preview only. Add --execute to switch familiar."
                });
                return 0;
            }
            var (client, session) = await OpenForActionAsync(role);
            await using var _ = client;
            await using var __ = session;
            var result = await session.Character.SetFamiliarAsync(numericFamId);
            WriteJson(new
            {
                command = "familiar",
                executed = true,
                role = role.ToString(),
                action = "use",
                familiarId = numericFamId,
                status = result.Status.ToString(),
                completed = result.Completed,
                rejection = result.Rejection
            });
            return result.Status == ActionStatus.Done ? 0 : 3;
        }

        if (!execute)
        {
            var (client, session) = await OpenReadOnlyNoReconnectAsync(role);
            await using var _ = client;
            await using var __ = session;
            var familiars = await session.Character.GetFamiliarsAsync();
            var matched = ResolveFamiliarByName(familiars, useTrimmed);
            WriteJson(new
            {
                command = "familiar",
                previewOnly = true,
                executed = false,
                readOnly = true,
                role = role.ToString(),
                action = "use",
                familiarId = matched.FamiliarId,
                species = matched.Species,
                customName = matched.CustomName,
                note = "Preview only. Add --execute to switch familiar."
            });
            return 0;
        }

        var (execFamClient, execFamSession) = await OpenForActionAsync(role);
        await using var __fc = execFamClient;
        await using var __fs = execFamSession;
        var owned = await execFamSession.Character.GetFamiliarsAsync();
        var targetFam = ResolveFamiliarByName(owned, useTrimmed);
        var switchResult = await execFamSession.Character.SetFamiliarAsync(targetFam.FamiliarId);
        WriteJson(new
        {
            command = "familiar",
            executed = true,
            role = role.ToString(),
            action = "use",
            familiarId = targetFam.FamiliarId,
            species = targetFam.Species,
            customName = targetFam.CustomName,
            status = switchResult.Status.ToString(),
            completed = switchResult.Completed,
            rejection = switchResult.Rejection
        });
        return switchResult.Status == ActionStatus.Done ? 0 : 3;
    }

    /// <summary>use --role R --item ID_OR_NAME [--qty N] [--execute]</summary>
    internal static async Task<int> UseCommandAsync(string[] args)
    {
        StrictOptions.Only(args, new[] { "--role", "--item", "--qty" }, new[] { "--execute" });
        var role = StrictOptions.Role(args);
        var itemArg = StrictOptions.Value(args, "--item")
            ?? throw new ArgumentException("--item ID_OR_NAME is required.");
        var qty = StrictOptions.Int(args, "--qty", 1, 1, 1_000);
        var execute = HasFlag(args, "--execute");

        await using var lookupClient = CreateClient();
        var catalog = LoadGearCatalog(lookupClient.Options.DataDirectory);
        var (itemId, itemName, _, _, _) = ResolveItemArg(itemArg, catalog, lookupClient.Data);

        if (!execute)
        {
            WriteJson(new
            {
                command = "use",
                previewOnly = true,
                executed = false,
                role = role.ToString(),
                itemId,
                itemName,
                quantity = qty,
                note = "Preview only. Add --execute to use the item."
            });
            return 0;
        }

        var (client, session) = await OpenForActionAsync(role);
        await using var _ = client;
        await using var __ = session;
        var result = await session.Character.UseAsync(itemId, qty);
        WriteJson(new
        {
            command = "use",
            executed = true,
            role = role.ToString(),
            itemId,
            itemName,
            requested = qty,
            used = result.Completed,
            status = result.Status.ToString(),
            complete = result.Status == ActionStatus.Done && result.Completed == qty,
            rejection = result.Rejection
        });
        return result.Status == ActionStatus.Done && result.Completed == qty ? 0 : 3;
    }

    /// <summary>maximize --role R --goal GOAL [--execute]</summary>
    internal static async Task<int> MaximizeCommandAsync(string[] args)
    {
        StrictOptions.Only(args, new[] { "--role", "--goal" }, new[] { "--execute" });
        var role = StrictOptions.Role(args);
        var goalArg = StrictOptions.Value(args, "--goal")
            ?? throw new ArgumentException("--goal is required (e.g. +item, +meat, +adventures, +ml, +init, hot res, all res).");
        var goal = ModifierMaximizer.ParseGoal(goalArg);
        var execute = HasFlag(args, "--execute");

        var (client, session) = execute
            ? await OpenForActionAsync(role)
            : await OpenReadOnlyNoReconnectAsync(role);
        await using var _ = client;
        await using var __ = session;

        var status = await session.Character.GetStatusAsync(refresh: true);
        var equipment = await session.Inventory.GetEquipmentAsync(refresh: true);
        var inventory = await session.Inventory.GetAsync(refresh: true);
        var catalog = LoadGearCatalog(client.Options.DataDirectory);
        var plan = ModifierMaximizer.Maximize(catalog, status, equipment, inventory, goal);

        if (!execute)
        {
            WriteJson(new
            {
                command = "maximize",
                previewOnly = true,
                executed = false,
                readOnly = true,
                role = role.ToString(),
                goal = ModifierMaximizer.GoalCliKey(plan.Goal),
                goalLabel = plan.GoalLabel,
                currentScore = plan.CurrentScore,
                proposedScore = plan.ProposedScore,
                totalDelta = plan.TotalDelta,
                changes = plan.Changes.Select(c => new
                {
                    slot = c.Slot.ToString(),
                    currentItemId = c.CurrentItem?.Id,
                    currentItemName = c.CurrentItemName,
                    proposedItemId = c.ProposedItem?.Id,
                    proposedItemName = c.ProposedItemName,
                    currentValue = c.CurrentValue,
                    proposedValue = c.ProposedValue,
                    delta = c.Delta
                }).ToArray(),
                steps = plan.OrderedSteps.Select(s => new
                {
                    kind = s.Kind.ToString(),
                    slot = s.Slot.ToString(),
                    itemId = s.Item?.Id,
                    itemName = s.ItemName
                }).ToArray(),
                note = plan.OrderedSteps.Count == 0
                    ? "Already optimal for this goal."
                    : "Preview only. Add --execute to apply these equipment changes."
            });
            return 0;
        }

        var stepResults = new List<object>(plan.OrderedSteps.Count);
        var completed = 0;
        string? stoppedReason = null;

        foreach (var step in plan.OrderedSteps)
        {
            ActionResult outcome;
            try
            {
                outcome = step.Kind == MaximizerStepKind.Unequip
                    ? await session.Character.UnequipAsync(step.Slot)
                    : await session.Character.EquipAsync(step.Item!.Value, step.Slot);
            }
            catch (Exception ex)
            {
                stepResults.Add(new
                {
                    kind = step.Kind.ToString(),
                    slot = step.Slot.ToString(),
                    itemId = step.Item?.Id,
                    itemName = step.ItemName,
                    status = "Error",
                    completed = 0,
                    rejection = ex.Message,
                    errorType = ex.GetType().Name
                });
                stoppedReason = $"{ex.GetType().Name} on {step.Kind} {step.Slot}: {ex.Message}";
                break;
            }
            stepResults.Add(new
            {
                kind = step.Kind.ToString(),
                slot = step.Slot.ToString(),
                itemId = step.Item?.Id,
                itemName = step.ItemName,
                status = outcome.Status.ToString(),
                completed = outcome.Completed,
                rejection = outcome.Rejection
            });
            if (outcome.Status != ActionStatus.Done)
            {
                stoppedReason = outcome.Rejection ?? $"Stopped on {step.Kind} {step.Slot} ({outcome.Status}).";
                break;
            }
            completed++;
        }

        var complete = completed == plan.OrderedSteps.Count && stoppedReason is null;
        WriteJson(new
        {
            command = "maximize",
            executed = true,
            role = role.ToString(),
            goal = ModifierMaximizer.GoalCliKey(plan.Goal),
            goalLabel = plan.GoalLabel,
            currentScore = plan.CurrentScore,
            proposedScore = plan.ProposedScore,
            totalDelta = plan.TotalDelta,
            completedSteps = completed,
            totalSteps = plan.OrderedSteps.Count,
            complete,
            stoppedReason,
            results = stepResults
        });
        return complete ? 0 : 3;
    }

    private static EquipSlot ParseEquipSlot(string value) => value.Trim().ToLowerInvariant() switch
    {
        "hat" => EquipSlot.Hat,
        "back" or "container" => EquipSlot.Back,
        "shirt" => EquipSlot.Shirt,
        "weapon" => EquipSlot.Weapon,
        "offhand" or "off-hand" => EquipSlot.OffHand,
        "pants" => EquipSlot.Pants,
        "acc1" or "accessory1" => EquipSlot.Accessory1,
        "acc2" or "accessory2" => EquipSlot.Accessory2,
        "acc3" or "accessory3" => EquipSlot.Accessory3,
        "familiar" or "familiarequip" => EquipSlot.Familiar,
        _ => throw new ArgumentException($"Unknown slot '{value}'. Valid slots: hat, back, shirt, weapon, offhand, pants, acc1, acc2, acc3, familiar.")
    };

    private static (int ItemId, string Name, EquipSlot? InferredSlot, IReadOnlyList<EquipSlot> AllowedSlots, bool FoundInCatalog)
        ResolveItemArg(string value, KoLmafiaCatalog catalog, GameData data)
    {
        var trimmed = value.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId))
        {
            if (numericId <= 0)
                throw new ArgumentException($"Item ID must be positive, got '{value}'.");
            var idKey = numericId.ToString(CultureInfo.InvariantCulture);
            var mafiaItem = catalog.Items.FirstOrDefault(i => string.Equals(i.Id, idKey, StringComparison.Ordinal));
            if (mafiaItem is not null)
            {
                var allowed = AllowedSlotsFromPrimaryUse(mafiaItem.PrimaryUse);
                var inferred = allowed.Count > 0 ? allowed[0] : (EquipSlot?)null;
                return (numericId, mafiaItem.Name, inferred, allowed, true);
            }
            var info = data.Item(numericId);
            return (numericId, info?.Name ?? $"Item #{idKey}", info?.Slot, info?.Slot is { } s ? [s] : Array.Empty<EquipSlot>(), info is not null);
        }

        // Collect ALL exact name matches (raw or HTML-decoded) to reject ambiguous item names like "fire flower".
        var matches = catalog.Items
            .Where(i => string.Equals(i.Name?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)
                || (i.Name is not null && i.Name.Contains('&')
                    && string.Equals(System.Net.WebUtility.HtmlDecode(i.Name).Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(i => i.Id, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToArray();

        if (matches.Length > 1)
        {
            var options = string.Join(", ", matches
                .OrderBy(m => int.TryParse(m.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue)
                .Select(m =>
                {
                    var uses = m.PrimaryUse.Count > 0 ? string.Join("/", m.PrimaryUse) : "item";
                    return $"#{m.Id} ({uses})";
                }));
            throw new ArgumentException($"Ambiguous item name '{value}' matches multiple items: {options}. Pass a numeric item ID.");
        }

        if (matches.Length == 1 && int.TryParse(matches[0].Id, NumberStyles.None, CultureInfo.InvariantCulture, out var resolvedId))
        {
            var allowed = AllowedSlotsFromPrimaryUse(matches[0].PrimaryUse);
            var inferred = allowed.Count > 0 ? allowed[0] : (EquipSlot?)null;
            return (resolvedId, matches[0].Name, inferred, allowed, true);
        }

        var found = data.FindItem(trimmed)
            ?? throw new ArgumentException($"Unknown item '{value}'. Pass an exact item name or numeric item ID.");
        return (found.Item.Id, found.Name, found.Slot, found.Slot is { } fs ? [fs] : Array.Empty<EquipSlot>(), true);
    }

    private static IReadOnlyList<EquipSlot> AllowedSlotsFromPrimaryUse(IReadOnlyList<string> primaryUse)
    {
        var allowed = new List<EquipSlot>();
        static void AddUnique(List<EquipSlot> list, EquipSlot slot)
        {
            if (!list.Contains(slot)) list.Add(slot);
        }

        foreach (var raw in primaryUse)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "hat": AddUnique(allowed, EquipSlot.Hat); break;
                case "container": AddUnique(allowed, EquipSlot.Back); break;
                case "shirt": AddUnique(allowed, EquipSlot.Shirt); break;
                case "weapon": AddUnique(allowed, EquipSlot.Weapon); break;
                case "offhand": AddUnique(allowed, EquipSlot.OffHand); break;
                case "pants": AddUnique(allowed, EquipSlot.Pants); break;
                case "accessory":
                    AddUnique(allowed, EquipSlot.Accessory1);
                    AddUnique(allowed, EquipSlot.Accessory2);
                    AddUnique(allowed, EquipSlot.Accessory3);
                    break;
                case "familiar": AddUnique(allowed, EquipSlot.Familiar); break;
            }
        }
        return allowed;
    }

    private static void ValidateSlotCompatibility(
        int itemId, string itemName, EquipSlot targetSlot, IReadOnlyList<EquipSlot> allowedSlots, bool foundInCatalog)
    {
        if (!foundInCatalog)
            throw new ArgumentException(
                $"Item #{itemId.ToString(CultureInfo.InvariantCulture)} is not in the KoLmafia catalog; its compatible equipment slot cannot be verified.");
        if (allowedSlots.Contains(targetSlot)) return;
        var allowedText = allowedSlots.Count == 0
            ? "none (item is not equippable)"
            : string.Join(", ", allowedSlots);
        throw new ArgumentException(
            $"Item #{itemId.ToString(CultureInfo.InvariantCulture)} ({itemName}) cannot be equipped in slot {targetSlot}. Allowed slot(s): {allowedText}.");
    }

    private static AvailableOutfit ResolveOutfitByName(IReadOnlyList<AvailableOutfit> outfits, string query)
    {
        var exact = outfits.Where(o => string.Equals(o.Name, query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length == 1) return exact[0];
        if (exact.Length > 1)
            throw new ArgumentException($"Multiple outfits match '{query}'; pass the numeric outfit ID.");
        var partial = outfits.Where(o => o.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (partial.Length == 1) return partial[0];
        if (partial.Length > 1)
            throw new ArgumentException($"Ambiguous outfit name '{query}'; pass a more specific name or numeric outfit ID.");
        throw new ArgumentException($"No available outfit matches '{query}'.");
    }

    private static OwnedFamiliar ResolveFamiliarByName(IReadOnlyList<OwnedFamiliar> familiars, string query)
    {
        var exact = familiars.Where(f =>
            string.Equals(f.CustomName, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.Species, query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length == 1) return exact[0];
        if (exact.Length > 1)
            throw new ArgumentException($"Multiple familiars match '{query}'; pass the numeric familiar ID.");
        var partial = familiars.Where(f =>
            f.CustomName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || f.Species.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (partial.Length == 1) return partial[0];
        if (partial.Length > 1)
            throw new ArgumentException($"Ambiguous familiar '{query}'; pass a more specific name or numeric familiar ID.");
        throw new ArgumentException($"No owned familiar matches '{query}'.");
    }

    private static KoLmafiaCatalog LoadGearCatalog(string? configuredDataDirectory)
    {
        var path = configuredDataDirectory ?? new[]
        {
            Path.Combine(AppContext.BaseDirectory, "external", "kolmafia-data"),
            Path.Combine(AppContext.BaseDirectory, "kolmafia-data"),
            Path.Combine(Directory.GetCurrentDirectory(), "external", "kolmafia-data"),
        }.FirstOrDefault(Directory.Exists)
            ?? throw new InvalidOperationException("KoLmafia data directory not found.");
        var full = Path.GetFullPath(path);
        return GearCatalogs.GetOrAdd(full, dir => new MafiaDataLoader().Load(dir));
    }
}
