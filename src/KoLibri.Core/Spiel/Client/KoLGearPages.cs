using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using KoLibri.Core.Basis;

namespace KoLibri.Core.Spiel;

/// <summary>One familiar owned by the character as reported on <c>familiar.php</c>.</summary>
public sealed record KoLOwnedFamiliar(
    int FamiliarId,
    string Species,
    string CustomName,
    int Weight,
    int? EquippedItemId,
    string? EquippedItemName,
    bool IsActive);

/// <summary>One outfit selectable in <c>inventory.php?which=2</c> (standard &gt; 0, custom &lt; 0).</summary>
public sealed record KoLAvailableOutfit(
    int OutfitId,
    string Name,
    bool IsCustom);

/// <summary>Offline HTML parsers for KoL's terrarium (<c>familiar.php</c>) and outfits (<c>inventory.php?which=2</c>).</summary>
public static partial class KoLGearPageParser
{
    public static IReadOnlyList<KoLOwnedFamiliar> ParseFamiliars(
        string html,
        Func<int, string?>? speciesById = null,
        Func<string, int?>? itemIdByName = null,
        Func<string, (int Id, string Name)?>? itemByDescId = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        if (KoLHtmlResponseClassifier.Classify(html) == KoLHtmlResponseKind.LoginPage)
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.LoginPage, "KoL returned a login page.");

        var byId = new Dictionary<int, KoLOwnedFamiliar>();

        // Strip <select> dropdowns so unequipped familiar equipment options in inventory are never misread as equipped gear.
        var cleaned = SelectElementRegex().Replace(html, " ");

        // 1. Parse the "Current Familiar" header block if present.
        var currentMatch = CurrentFamiliarSectionRegex().Match(cleaned);
        if (currentMatch.Success)
        {
            var block = currentMatch.Value;
            if (TryExtractFamiliar(block, isActiveHint: true, speciesById, itemIdByName, itemByDescId) is { } active)
                MergeFamiliar(byId, active);
        }

        // 2. Parse every table row containing a familiar reference (fam(ID), newfam=ID, or action=unequip&famid=ID).
        foreach (Match rowMatch in TableRowRegex().Matches(cleaned))
        {
            var row = rowMatch.Value;
            if (row.Contains("<tr", StringComparison.OrdinalIgnoreCase) && row.IndexOf("<tr", 3, StringComparison.OrdinalIgnoreCase) >= 0)
                continue; // skip outer layout rows wrapping inner familiar rows

            if (TryExtractFamiliar(row, isActiveHint: false, speciesById, itemIdByName, itemByDescId) is { } fam)
                MergeFamiliar(byId, fam);
        }

        return byId.Values
            .OrderByDescending(f => f.IsActive)
            .ThenBy(f => f.FamiliarId)
            .ToArray();
    }

    public static IReadOnlyList<KoLAvailableOutfit> ParseOutfits(
        string html,
        Func<int, string?>? outfitNameById = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        if (KoLHtmlResponseClassifier.Classify(html) == KoLHtmlResponseKind.LoginPage)
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.LoginPage, "KoL returned a login page.");

        var selectMatch = OutfitSelectRegex().Match(html);
        if (!selectMatch.Success)
            return Array.Empty<KoLAvailableOutfit>();

        var body = selectMatch.Groups["body"].Value;
        var byId = new Dictionary<int, KoLAvailableOutfit>();

        foreach (Match option in OptionRegex().Matches(body))
        {
            var attrs = option.Groups["attrs"].Value;
            var valueMatch = ValueAttrRegex().Match(attrs);
            if (!valueMatch.Success) continue;

            var rawValue = (valueMatch.Groups["dq"].Success ? valueMatch.Groups["dq"].Value
                : valueMatch.Groups["sq"].Success ? valueMatch.Groups["sq"].Value
                : valueMatch.Groups["bare"].Value).Trim();

            if (!int.TryParse(rawValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) || id == 0)
                continue;

            var isCustom = id < 0;
            var label = CleanText(option.Groups["text"].Value);
            var catalogName = !isCustom ? outfitNameById?.Invoke(id) : null;
            var name = !string.IsNullOrWhiteSpace(label)
                ? label
                : !string.IsNullOrWhiteSpace(catalogName)
                    ? catalogName!
                    : $"Outfit #{id.ToString(CultureInfo.InvariantCulture)}";

            byId.TryAdd(id, new KoLAvailableOutfit(id, name, isCustom));
        }

        return byId.Values
            .OrderByDescending(o => o.IsCustom)
            .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.OutfitId)
            .ToArray();
    }

    private static KoLOwnedFamiliar? TryExtractFamiliar(
        string fragment,
        bool isActiveHint,
        Func<int, string?>? speciesById,
        Func<string, int?>? itemIdByName,
        Func<string, (int Id, string Name)?>? itemByDescId)
    {
        var id = ExtractFamiliarId(fragment);
        if (id is null or <= 0) return null;

        var isActive = isActiveHint
            || fragment.Contains("action=putback", StringComparison.OrdinalIgnoreCase)
            || fragment.Contains("put back in terrarium", StringComparison.OrdinalIgnoreCase);

        var (customName, weight, parsedSpecies) = ExtractIdentity(fragment);
        var catalogSpecies = speciesById?.Invoke(id.Value);
        var species = !string.IsNullOrWhiteSpace(catalogSpecies)
            ? catalogSpecies!.Trim()
            : !string.IsNullOrWhiteSpace(parsedSpecies)
                ? parsedSpecies!
                : $"Familiar #{id.Value.ToString(CultureInfo.InvariantCulture)}";

        var name = !string.IsNullOrWhiteSpace(customName) ? customName! : species;
        var (equippedItemId, equippedItemName) = ExtractEquippedItem(fragment, itemIdByName, itemByDescId);

        return new KoLOwnedFamiliar(id.Value, species, name, weight, equippedItemId, equippedItemName, isActive);
    }

    private static int? ExtractFamiliarId(string fragment)
    {
        foreach (var regex in new[] { FamOnClickRegex(), NewFamQueryRegex(), FamIdQueryRegex(), DataFamIdRegex() })
        {
            var match = regex.Match(fragment);
            if (match.Success && int.TryParse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                return id;
        }
        return null;
    }

    private static (string? CustomName, int Weight, string? Species) ExtractIdentity(string fragment)
    {
        var match = FamiliarIdentityRegex().Match(fragment);
        if (match.Success)
        {
            var customName = CleanText(match.Groups["name"].Value);
            var weight = int.TryParse(match.Groups["weight"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var w) ? w : 1;
            var rawSpecies = CleanText(match.Groups["species"].Value);
            var species = TrimSpeciesSuffix(rawSpecies);
            return (customName, weight, species);
        }

        // Fallback: plain text "Name, the N-pound Species" without <b>
        var plain = CleanText(fragment);
        var plainMatch = PlainFamiliarIdentityRegex().Match(plain);
        if (plainMatch.Success)
        {
            var customName = plainMatch.Groups["name"].Value.Trim();
            var weight = int.TryParse(plainMatch.Groups["weight"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var w) ? w : 1;
            var species = TrimSpeciesSuffix(plainMatch.Groups["species"].Value.Trim());
            return (customName, weight, species);
        }

        return (null, 1, null);
    }

    private static string TrimSpeciesSuffix(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var cut = raw.IndexOf('(');
        if (cut > 0) raw = raw[..cut];
        cut = raw.IndexOf('[');
        if (cut > 0) raw = raw[..cut];
        return raw.Trim().TrimEnd(',', '.', ';', ':');
    }

    private static (int? ItemId, string? ItemName) ExtractEquippedItem(
        string fragment,
        Func<string, int?>? itemIdByName,
        Func<string, (int Id, string Name)?>? itemByDescId)
    {
        int? itemId = null;
        string? itemName = null;

        // Pattern 1: descitem(...) with title/alt on <img> or inner text of <a>
        var imgDescMatch = DescItemImgRegex().Match(fragment);
        if (imgDescMatch.Success)
        {
            var descId = imgDescMatch.Groups["desc"].Value.Trim();
            var attrName = ExtractAttr(imgDescMatch.Value, "title") ?? ExtractAttr(imgDescMatch.Value, "alt");
            if (!string.IsNullOrWhiteSpace(attrName))
                itemName = CleanText(attrName);
            if (itemByDescId?.Invoke(descId) is { } resolved)
            {
                itemId = resolved.Id;
                itemName ??= resolved.Name;
            }
        }

        if (itemName is null)
        {
            var linkDescMatch = DescItemLinkRegex().Match(fragment);
            if (linkDescMatch.Success)
            {
                var descId = linkDescMatch.Groups["desc"].Value.Trim();
                var text = CleanText(linkDescMatch.Groups["text"].Value);
                if (!string.IsNullOrWhiteSpace(text)) itemName = text;
                if (itemByDescId?.Invoke(descId) is { } resolved)
                {
                    itemId = resolved.Id;
                    itemName ??= resolved.Name;
                }
            }
        }

        // Pattern 2: explicit data-itemid or whichitem near unequip
        var explicitIdMatch = ExplicitItemIdRegex().Match(fragment);
        if (explicitIdMatch.Success && int.TryParse(explicitIdMatch.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) && parsedId > 0)
            itemId ??= parsedId;

        // Pattern 3: <b>Item Name</b> right before action=unequip (common KoL layout for equipped familiar gear)
        if (itemName is null && fragment.Contains("action=unequip", StringComparison.OrdinalIgnoreCase))
        {
            var boldMatch = EquippedBoldBeforeUnequipRegex().Match(fragment);
            if (boldMatch.Success)
            {
                var candidate = CleanText(boldMatch.Groups["name"].Value);
                if (!string.IsNullOrWhiteSpace(candidate)
                    && !candidate.Equals("unequip", StringComparison.OrdinalIgnoreCase)
                    && !candidate.Equals("Equipped:", StringComparison.OrdinalIgnoreCase))
                    itemName = candidate;
            }
        }

        if (itemId is null && !string.IsNullOrWhiteSpace(itemName))
            itemId = itemIdByName?.Invoke(itemName);

        return (itemId, itemName);
    }

    private static string? ExtractAttr(string tag, string attrName)
    {
        var match = Regex.Match(tag, $@"\b{attrName}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        return match.Groups[1].Success ? match.Groups[1].Value
            : match.Groups[2].Success ? match.Groups[2].Value
            : match.Groups[3].Value;
    }

    private static void MergeFamiliar(Dictionary<int, KoLOwnedFamiliar> map, KoLOwnedFamiliar incoming)
    {
        if (!map.TryGetValue(incoming.FamiliarId, out var existing))
        {
            map[incoming.FamiliarId] = incoming;
            return;
        }
        map[incoming.FamiliarId] = existing with
        {
            IsActive = existing.IsActive || incoming.IsActive,
            Weight = Math.Max(existing.Weight, incoming.Weight),
            CustomName = string.IsNullOrWhiteSpace(existing.CustomName) ? incoming.CustomName : existing.CustomName,
            Species = string.IsNullOrWhiteSpace(existing.Species) ? incoming.Species : existing.Species,
            EquippedItemId = existing.EquippedItemId ?? incoming.EquippedItemId,
            EquippedItemName = existing.EquippedItemName ?? incoming.EquippedItemName
        };
    }

    private static string CleanText(string html)
    {
        var noTags = TagRegex().Replace(html, " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        return WhitespaceRegex().Replace(decoded, " ").Trim();
    }

    [GeneratedRegex(@"(?is)<select\b[^>]*>.*?</select>", RegexOptions.CultureInvariant)]
    private static partial Regex SelectElementRegex();

    [GeneratedRegex(@"(?is)Current Familiar\s*:.*?(?=Terrarium|Your Terrarium|<tr\b[^>]*class\s*=\s*['""]?famrow|$)", RegexOptions.CultureInvariant)]
    private static partial Regex CurrentFamiliarSectionRegex();

    [GeneratedRegex(@"(?is)<tr\b[^>]*>.*?</tr>", RegexOptions.CultureInvariant)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex(@"(?i)\bfam\s*\(\s*(?<id>\d+)\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex FamOnClickRegex();

    [GeneratedRegex(@"(?i)[?&]newfam=(?<id>\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex NewFamQueryRegex();

    [GeneratedRegex(@"(?i)[?&]famid=(?<id>\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex FamIdQueryRegex();

    [GeneratedRegex(@"(?i)\bdata-famid\s*=\s*['""]?(?<id>\d+)['""]?", RegexOptions.CultureInvariant)]
    private static partial Regex DataFamIdRegex();

    [GeneratedRegex(@"(?is)<b\b[^>]*>(?<name>[^<]{1,120})</b>\s*,?\s*(?:the\s+)?(?<weight>\d+)(?:-|\s+)pound\s+(?<species>[^<(\[]+)", RegexOptions.CultureInvariant)]
    private static partial Regex FamiliarIdentityRegex();

    [GeneratedRegex(@"(?i)(?<name>[^,:\r\n]{1,80}),\s*the\s+(?<weight>\d+)(?:-|\s+)pound\s+(?<species>[^(\[\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PlainFamiliarIdentityRegex();

    [GeneratedRegex(@"(?is)<img\b[^>]*descitem\s*\(\s*['""]?(?<desc>\d+)['""]?\s*\)[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex DescItemImgRegex();

    [GeneratedRegex(@"(?is)<a\b[^>]*descitem\s*\(\s*['""]?(?<desc>\d+)['""]?\s*\)[^>]*>(?<text>.*?)</a>", RegexOptions.CultureInvariant)]
    private static partial Regex DescItemLinkRegex();

    [GeneratedRegex(@"(?i)(?:\bdata-itemid\s*=\s*['""]?|[?&]whichitem=)(?<id>\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitItemIdRegex();

    [GeneratedRegex(@"(?is)<b\b[^>]*>(?<name>[^<]{1,120})</b>\s*(?:</[^>]+>\s*)*[\(\[]?\s*<a\b[^>]*action=unequip", RegexOptions.CultureInvariant)]
    private static partial Regex EquippedBoldBeforeUnequipRegex();

    [GeneratedRegex(@"(?is)<select\b[^>]*\bname\s*=\s*(?:""whichoutfit""|'whichoutfit'|whichoutfit(?=[\s>]))[^>]*>(?<body>.*?)</select>", RegexOptions.CultureInvariant)]
    private static partial Regex OutfitSelectRegex();

    [GeneratedRegex(@"(?is)<option\b(?<attrs>[^>]*)>(?<text>.*?)</option>", RegexOptions.CultureInvariant)]
    private static partial Regex OptionRegex();

    [GeneratedRegex(@"(?i)\bvalue\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<bare>[^\s>]+))", RegexOptions.CultureInvariant)]
    private static partial Regex ValueAttrRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
