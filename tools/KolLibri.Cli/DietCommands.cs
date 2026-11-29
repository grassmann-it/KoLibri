using System.Globalization;
using KoLibri;

internal static partial class KolibriCli
{
    private const int MilkOfMagnesiumItemId = 1650;

    /// <summary>diet preview [--role main|mallbot] [--kind all|food|drink|spleen] [--top N] [--refresh]</summary>
    internal static async Task<int> DietCommandAsync(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintDietHelp(Console.Out);
            return 0;
        }
        return args[0].ToLowerInvariant() switch
        {
            "preview" => await DietPreviewAsync(args[1..]),
            _ => throw new ArgumentException($"Unknown diet subcommand '{args[0]}'. Use: diet preview [--role main|mallbot] [--kind all|food|drink|spleen] [--top N] [--refresh]")
        };
    }

    internal static void PrintDietHelp(TextWriter w)
    {
        w.WriteLine("  diet preview [--role main|mallbot] [--kind all|food|drink|spleen] [--top N] [--refresh]   read-only consumable ranking and greedy diet plan");
    }

    internal static async Task<int> DietPreviewAsync(string[] args)
    {
        if (args.Any(IsHelp))
        {
            PrintDietHelp(Console.Out);
            return 0;
        }
        StrictOptions.Only(args, new[] { "--role", "--kind", "--top" }, new[] { "--refresh" });
        var role = StrictOptions.Role(args);
        var kind = (StrictOptions.Value(args, "--kind") ?? "all").Trim().ToLowerInvariant();
        if (kind is not ("all" or "food" or "drink" or "spleen"))
            throw new ArgumentException($"--kind must be all, food, drink, or spleen, got '{kind}'.");
        var top = StrictOptions.Int(args, "--top", 50, 1, 1_000);
        var refresh = HasFlag(args, "--refresh");

        var (client, session) = await OpenAsync(role);
        await using var _ = client;
        await using var __ = session;

        var status = await session.Character.GetStatusAsync(refresh);
        var inventory = await session.Inventory.GetAsync(refresh);
        var result = BuildDietPreview(role, kind, top, status, inventory, client.Data);
        WriteJson(result);
        return 0;
    }

    private sealed record DietCandidate(
        int ItemId,
        string Name,
        string Kind,
        int Quantity,
        int OrganSize,
        int LevelRequired,
        bool MeetsLevel,
        string? Quality,
        int AdventuresMin,
        int AdventuresMax,
        double AverageAdventures,
        double AdventuresPerOrgan);

    private sealed record DietPlanStep(
        int ItemId,
        string Name,
        string Kind,
        int Quantity,
        int OrganSize,
        int TotalOrganCost,
        double AverageAdventures,
        double ProjectedAdventures,
        double AdventuresPerOrgan);

    internal static object BuildDietPreview(
        AccountRole role,
        string kind,
        int top,
        Status status,
        Inventory inventory,
        GameData data)
    {
        var candidates = new List<DietCandidate>();
        foreach (var invItem in inventory.Items)
        {
            if (invItem.Quantity <= 0) continue;
            var info = data.Item(invItem.Item) ?? data.FindItem(invItem.Name);
            if (info is null || info.Use is not (ItemUse.Food or ItemUse.Drink or ItemUse.Spleen))
                continue;
            var itemKind = info.Use switch
            {
                ItemUse.Food => "food",
                ItemUse.Drink => "drink",
                _ => "spleen"
            };
            if (kind != "all" && itemKind != kind) continue;
            candidates.Add(new DietCandidate(
                ItemId: invItem.Item.Id,
                Name: info.Name,
                Kind: itemKind,
                Quantity: invItem.Quantity,
                OrganSize: info.OrganSize,
                LevelRequired: info.LevelRequired,
                MeetsLevel: status.Level >= info.LevelRequired,
                Quality: info.Quality,
                AdventuresMin: info.AdventuresMin,
                AdventuresMax: info.AdventuresMax,
                AverageAdventures: info.AverageAdventures,
                AdventuresPerOrgan: info.AdventuresPerOrgan));
        }

        var sorted = candidates
            .OrderByDescending(c => c.AdventuresPerOrgan)
            .ThenByDescending(c => c.AverageAdventures)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var remFood = RemainingCapacity(status.Fullness) ?? 0;
        var remDrink = RemainingCapacity(status.Inebriety) ?? 0;
        var remSpleen = RemainingCapacity(status.Spleen) ?? 0;
        var plan = new List<DietPlanStep>();

        foreach (var c in sorted)
        {
            if (!c.MeetsLevel || c.OrganSize <= 0 || c.AverageAdventures <= 0) continue;
            var remaining = c.Kind switch
            {
                "food" => remFood,
                "drink" => remDrink,
                _ => remSpleen
            };
            if (remaining < c.OrganSize) continue;
            var take = Math.Min(c.Quantity, remaining / c.OrganSize);
            if (take <= 0) continue;

            var cost = take * c.OrganSize;
            switch (c.Kind)
            {
                case "food": remFood -= cost; break;
                case "drink": remDrink -= cost; break;
                default: remSpleen -= cost; break;
            }

            plan.Add(new DietPlanStep(
                ItemId: c.ItemId,
                Name: c.Name,
                Kind: c.Kind,
                Quantity: take,
                OrganSize: c.OrganSize,
                TotalOrganCost: cost,
                AverageAdventures: Math.Round(c.AverageAdventures, 2),
                ProjectedAdventures: Math.Round(take * c.AverageAdventures, 2),
                AdventuresPerOrgan: Math.Round(c.AdventuresPerOrgan, 2)));
        }

        var hasOde = status.Effects.Any(e => string.Equals(e.Name, "Ode to Booze", StringComparison.OrdinalIgnoreCase));
        var hasGotMilk = status.Effects.Any(e => string.Equals(e.Name, "Got Milk", StringComparison.OrdinalIgnoreCase));
        var milkCount = inventory.Count(MilkOfMagnesiumItemId);

        var warnings = new List<string>();
        var drinkRelevant = plan.Any(p => p.Kind == "drink")
            || ((kind is "all" or "drink") && sorted.Any(c => c.Kind == "drink"));
        if (drinkRelevant && !hasOde)
            warnings.Add("Ode to Booze is not active (+1 adventure per drunkenness). Cast The Ode to Booze before drinking.");

        var foodRelevant = plan.Any(p => p.Kind == "food")
            || ((kind is "all" or "food") && sorted.Any(c => c.Kind == "food"));
        if (foodRelevant && !hasGotMilk)
        {
            warnings.Add(milkCount > 0
                ? $"Got Milk is not active (Milk of Magnesium adds bonus adventures when eating; {milkCount.ToString(CultureInfo.InvariantCulture)} × milk of magnesium (#{MilkOfMagnesiumItemId}) in inventory)."
                : $"Got Milk is not active (Milk of Magnesium adds bonus adventures when eating; 0 × milk of magnesium (#{MilkOfMagnesiumItemId}) in inventory).");
        }

        return new
        {
            command = "diet preview",
            readOnly = true,
            previewOnly = true,
            role = role.ToString(),
            kind,
            top,
            playerName = status.PlayerName,
            level = status.Level,
            organs = new
            {
                fullness = OrganDocument(status.Fullness),
                inebriety = OrganDocument(status.Inebriety),
                spleen = OrganDocument(status.Spleen)
            },
            activeEffects = new
            {
                odeToBooze = hasOde,
                gotMilk = hasGotMilk
            },
            milkOfMagnesiumCount = milkCount,
            items = sorted.Take(top).Select(c => new
            {
                itemId = c.ItemId,
                name = c.Name,
                kind = c.Kind,
                quantity = c.Quantity,
                organSize = c.OrganSize,
                levelRequired = c.LevelRequired,
                meetsLevel = c.MeetsLevel,
                quality = c.Quality,
                adventuresMin = c.AdventuresMin,
                adventuresMax = c.AdventuresMax,
                averageAdventures = Math.Round(c.AverageAdventures, 2),
                adventuresPerOrgan = Math.Round(c.AdventuresPerOrgan, 2)
            }).ToArray(),
            suggestedPlan = plan.Select(p => new
            {
                itemId = p.ItemId,
                name = p.Name,
                kind = p.Kind,
                quantity = p.Quantity,
                organSize = p.OrganSize,
                totalOrganCost = p.TotalOrganCost,
                averageAdventures = p.AverageAdventures,
                projectedAdventures = p.ProjectedAdventures,
                adventuresPerOrgan = p.AdventuresPerOrgan
            }).ToArray(),
            projectedAdventures = Math.Round(plan.Sum(p => p.ProjectedAdventures), 2),
            warnings = warnings.ToArray()
        };
    }

    internal static int? RemainingCapacity(OrganState organ)
        => organ.Limit is { } limit ? Math.Max(0, limit - organ.Current) : null;

    internal static object OrganDocument(OrganState organ) => new
    {
        current = organ.Current,
        limit = organ.Limit,
        remaining = RemainingCapacity(organ)
    };
}
