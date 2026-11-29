using System.Collections.Concurrent;
using System.Globalization;
using KoLibri;
using KoLibri.Extras;

internal static partial class KolibriCli
{
    private const int MilkOfMagnesiumItemId = 1650;
    private static readonly ConcurrentDictionary<string, ItemClassifier?> DietClassifiers = new(StringComparer.Ordinal);

    /// <summary>diet preview [--role main|mallbot] [--kind all|food|drink|spleen] [--top N] [--refresh]</summary>
    internal static async Task<int> DietCommandAsync(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0]) || args[0] == "-?")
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
        if ((args.Length > 0 && IsHelp(args[0]))
            || args.Any(a => a is "-h" or "--help" or "-?"))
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

        var (client, session) = await OpenReadOnlyNoReconnectAsync(role);
        await using var _ = client;
        await using var __ = session;

        var status = await session.Character.GetStatusAsync(refresh);
        var inventory = await session.Inventory.GetAsync(refresh);
        var classifier = LoadDietClassifier(client.Options.DataDirectory);
        var result = BuildDietPreview(role, kind, top, status, inventory, client.Data, classifier);
        WriteJson(result);
        return 0;
    }

    private sealed record DietOrganCost(string Kind, int? Size);

    private sealed record DietCandidate(
        int ItemId,
        string Name,
        string Kind,
        int Quantity,
        int OrganSize,
        IReadOnlyList<DietOrganCost> OrganCosts,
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

    private static ItemClassifier? LoadDietClassifier(string? configuredDataDirectory)
    {
        var path = configuredDataDirectory ?? new[]
        {
            Path.Combine(AppContext.BaseDirectory, "external", "kolmafia-data"),
            Path.Combine(AppContext.BaseDirectory, "kolmafia-data"),
            Path.Combine(Directory.GetCurrentDirectory(), "external", "kolmafia-data"),
        }.FirstOrDefault(Directory.Exists);
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return null;
        var full = Path.GetFullPath(path);
        return DietClassifiers.GetOrAdd(full, dir =>
        {
            var catalog = new MafiaDataLoader().Load(dir);
            return new ItemClassifier(catalog);
        });
    }

    private static IReadOnlyList<DietOrganCost> ResolveOrganCosts(
        int itemId,
        string primaryKind,
        int primaryOrganSize,
        ItemClassifier? classifier)
    {
        var costs = new List<DietOrganCost>();
        if (classifier is not null)
        {
            var classified = classifier.Classify(itemId);
            foreach (var c in classified.OrganCosts)
            {
                var organKind = c.Organ switch
                {
                    ItemOrgan.Food => "food",
                    ItemOrgan.Drink => "drink",
                    ItemOrgan.Spleen => "spleen",
                    _ => null
                };
                if (organKind is null) continue;
                costs.Add(new DietOrganCost(organKind, c.Size));
            }
        }

        if (costs.Count == 0 && primaryOrganSize > 0)
            costs.Add(new DietOrganCost(primaryKind, primaryOrganSize));
        else if (primaryOrganSize > 0 && !costs.Any(c => c.Kind == primaryKind))
            costs.Insert(0, new DietOrganCost(primaryKind, primaryOrganSize));

        return costs;
    }

    internal static object BuildDietPreview(
        AccountRole role,
        string kind,
        int top,
        Status status,
        Inventory inventory,
        GameData data,
        ItemClassifier? classifier = null)
    {
        classifier ??= LoadDietClassifier(null);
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
            var organCosts = ResolveOrganCosts(invItem.Item.Id, itemKind, info.OrganSize, classifier);
            candidates.Add(new DietCandidate(
                ItemId: invItem.Item.Id,
                Name: info.Name,
                Kind: itemKind,
                Quantity: invItem.Quantity,
                OrganSize: info.OrganSize,
                OrganCosts: organCosts,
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
            .ThenBy(c => c.ItemId)
            .ToArray();

        var remFood = RemainingCapacity(status.Fullness);
        var remDrink = RemainingCapacity(status.Inebriety);
        var remSpleen = RemainingCapacity(status.Spleen);
        var plan = new List<DietPlanStep>();

        foreach (var c in sorted)
        {
            if (!c.MeetsLevel || c.OrganSize <= 0 || c.AverageAdventures <= 0 || c.OrganCosts.Count == 0)
                continue;

            var take = c.Quantity;
            var hasPositiveCost = false;
            foreach (var organCost in c.OrganCosts)
            {
                if (organCost.Size is not { } size)
                {
                    take = 0;
                    break;
                }
                if (size <= 0) continue;
                hasPositiveCost = true;
                var remaining = organCost.Kind switch
                {
                    "food" => remFood,
                    "drink" => remDrink,
                    "spleen" => remSpleen,
                    _ => null
                };
                if (remaining is not { } available || available < size)
                {
                    take = 0;
                    break;
                }
                take = Math.Min(take, available / size);
            }
            if (!hasPositiveCost || take <= 0) continue;

            foreach (var organCost in c.OrganCosts)
            {
                if (organCost.Size is not { } size || size <= 0) continue;
                var organTotal = take * size;
                switch (organCost.Kind)
                {
                    case "food": remFood = remFood!.Value - organTotal; break;
                    case "drink": remDrink = remDrink!.Value - organTotal; break;
                    case "spleen": remSpleen = remSpleen!.Value - organTotal; break;
                }
            }

            var cost = take * c.OrganSize;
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

        var hasOde = status.Effects.Any(e => e.Turns > 0 && string.Equals(e.Name, "Ode to Booze", StringComparison.OrdinalIgnoreCase));
        var hasGotMilk = status.Effects.Any(e => e.Turns > 0 && string.Equals(e.Name, "Got Milk", StringComparison.OrdinalIgnoreCase));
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
