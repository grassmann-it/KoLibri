using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace KoLibri.Desktop;

/// <summary>
/// One adventure job: the turn budget, the optional item stop and the fight limits. The batch form
/// and the location menu both build it the same way, so neither can start a different run.
/// </summary>
public sealed record AdventureJob(int Turns, string? ItemId, int MaxFightRounds, int MinimumHpPercent)
{
    private static readonly Regex SuggestedItemRegex = new(@"^(?<name>.+?)\s*\(#(?<id>-?\d+)\)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// The combat plan for fights in this job as rule text (0.4 AutoCombatPolicy DSL or JSON, see
    /// <see cref="CombatStrategies.FromRules"/>); null means attack.
    /// </summary>
    public string? CombatRules { get; init; }

    /// <summary>Healing, upkeep, monster/turtle stops and choice defaults of the batch; null = the plain batch.</summary>
    public FarmOptions? Farm { get; init; }

    /// <summary>The one default turn budget (matches the "turnBudget" setting default).</summary>
    public const int DefaultTurns = 100;

    /// <summary>
    /// Blank item text means no item stop; otherwise accepts a positive item ID, a suggestion formatted
    /// as "Name (#123)", or (when <paramref name="catalog"/> is given) an exact or unique substring item name.
    /// </summary>
    public static bool TryParseItem(string? text, out string? itemId, out string? error, KoLmafiaCatalog? catalog = null)
    {
        itemId = null;
        error = null;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return true;

        var catalogHasItems = catalog is not null && catalog.Items.Any();
        var validItems = catalogHasItems
            ? catalog!.Items
                .Where(i => int.TryParse(i.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                            && !string.IsNullOrWhiteSpace(i.Name))
                .GroupBy(i => i.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToArray()
            : Array.Empty<MafiaItemRecord>();

        // 1. Plain integer text is always an item ID (an item literally named "0" exists), so it never reaches the name match.
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId))
        {
            if (numericId <= 0)
            {
                error = "Enter a positive item ID or leave it blank.";
                return false;
            }
            var numericText = numericId.ToString(CultureInfo.InvariantCulture);
            if (catalogHasItems && !validItems.Any(i => string.Equals(i.Id, numericText, StringComparison.Ordinal)))
            {
                error = $"Unknown item ID #{numericText}.";
                return false;
            }
            itemId = numericText;
            return true;
        }

        // 2. Exact full-name match before any "(#ID)" suffix: real item names may themselves end in "(#1)" (Steam Card: Dungeon Fist (#1)).
        if (catalogHasItems)
        {
            var exact = validItems
                .Where(i => NameEquals(i.Name, trimmed))
                .OrderBy(i => int.Parse(i.Id, CultureInfo.InvariantCulture))
                .ToArray();
            if (exact.Length == 1)
            {
                itemId = exact[0].Id;
                return true;
            }
            if (exact.Length > 1)
            {
                var ids = string.Join(", ", exact.Select(i => $"#{i.Id}"));
                error = $"Multiple items are named \"{trimmed}\" ({ids}). Pick one from suggestions or enter the item ID.";
                return false;
            }
        }

        // 3. Suggestion format "Name (#ID)": the name must agree with the catalog entry of that ID.
        var suggestedMatch = SuggestedItemRegex.Match(trimmed);
        if (suggestedMatch.Success)
        {
            if (!int.TryParse(suggestedMatch.Groups["id"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var suggestedId)
                || suggestedId <= 0)
            {
                error = "Enter a positive item ID or leave it blank.";
                return false;
            }
            var idText = suggestedId.ToString(CultureInfo.InvariantCulture);
            if (catalogHasItems)
            {
                var byId = validItems.FirstOrDefault(i => string.Equals(i.Id, idText, StringComparison.Ordinal));
                if (byId is null)
                {
                    error = $"No item with ID #{idText} was found in the catalog.";
                    return false;
                }
                var namePart = suggestedMatch.Groups["name"].Value.Trim();
                if (!NameEquals(byId.Name, namePart))
                {
                    error = $"Item name '{namePart}' does not match item #{idText} ({WebUtility.HtmlDecode(byId.Name)}).";
                    return false;
                }
            }
            itemId = idText;
            return true;
        }

        if (!catalogHasItems)
        {
            error = "Enter a positive item ID or leave it blank.";
            return false;
        }

        var partial = validItems
            .Where(i => i.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                        || WebUtility.HtmlDecode(i.Name).Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => int.Parse(i.Id, CultureInfo.InvariantCulture))
            .ToArray();
        if (partial.Length == 1)
        {
            itemId = partial[0].Id;
            return true;
        }
        if (partial.Length > 1)
        {
            error = $"Multiple items match \"{trimmed}\". Pick one from suggestions or enter the item ID.";
            return false;
        }

        error = $"No item matches \"{trimmed}\". Enter an item name or positive ID.";
        return false;
    }

    private static bool NameEquals(string catalogName, string text)
        => string.Equals(catalogName, text, StringComparison.OrdinalIgnoreCase)
           || string.Equals(WebUtility.HtmlDecode(catalogName), text, StringComparison.OrdinalIgnoreCase);

    /// <summary>Formats up to <paramref name="limit"/> item suggestions as "Name (#ID)" for autocomplete.</summary>
    public static IReadOnlyList<string> SuggestItems(string? query, KoLmafiaCatalog? catalog, int limit = 8)
    {
        if (catalog is null || limit <= 0) return Array.Empty<string>();
        var trimmed = query?.Trim();
        if (string.IsNullOrEmpty(trimmed) || SuggestedItemRegex.IsMatch(trimmed))
            return Array.Empty<string>();

        var idNeedle = trimmed.TrimStart('#');
        var numericNeedle = idNeedle.Length > 0 && idNeedle.All(char.IsDigit);

        return catalog.Items
            .Where(i => int.TryParse(i.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                        && !string.IsNullOrWhiteSpace(i.Name))
            .GroupBy(i => i.Id, StringComparer.Ordinal)
            .Select(g =>
            {
                var item = g.First();
                var decoded = WebUtility.HtmlDecode(item.Name);
                var rank = Rank(item.Id, item.Name, decoded, trimmed, idNeedle, numericNeedle);
                return (Item: item, Decoded: decoded, Rank: rank);
            })
            .Where(x => x.Rank > 0)
            .OrderByDescending(x => x.Rank)
            .ThenBy(x => x.Decoded.Length)
            .ThenBy(x => x.Decoded, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => int.Parse(x.Item.Id, CultureInfo.InvariantCulture))
            .Take(limit)
            .Select(x => $"{x.Decoded} (#{x.Item.Id})")
            .ToArray();

        static int Rank(string id, string rawName, string decodedName, string q, string idQ, bool isNum)
        {
            if (isNum && string.Equals(id, idQ, StringComparison.Ordinal)) return 5;
            if (string.Equals(decodedName, q, StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawName, q, StringComparison.OrdinalIgnoreCase)) return 4;
            if (decodedName.StartsWith(q, StringComparison.OrdinalIgnoreCase)
                || rawName.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 3;
            if (isNum && id.StartsWith(idQ, StringComparison.Ordinal)) return 2;
            if (decodedName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || rawName.Contains(q, StringComparison.OrdinalIgnoreCase)) return 1;
            return 0;
        }
    }

    /// <summary>Builds the job from the form values and the combat limits; null with an error for bad input.</summary>
    public static AdventureJob? TryCreate(
        decimal? turns, string? itemText, int maxFightRounds, int minimumHpPercent, out string? error,
        KoLmafiaCatalog? catalog = null)
    {
        if (!TryParseItem(itemText, out var item, out error, catalog)) return null;
        var count = (int)Math.Clamp(turns ?? DefaultTurns, 1, 1_000);
        return new AdventureJob(count, item, maxFightRounds, minimumHpPercent);
    }
}
