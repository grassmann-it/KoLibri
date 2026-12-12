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
        var kind = KoLHtmlResponseClassifier.Classify(html);
        if (kind == KoLHtmlResponseKind.LoginPage)
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.LoginPage, "KoL returned a login page.");
        if (kind == KoLHtmlResponseKind.Empty)
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.Empty, "KoL returned an empty HTML response for the terrarium.");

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

        // 2. Parse every innermost <tr> row structurally (outer layout tables never swallow inner familiar rows).
        foreach (var row in EnumerateInnermostTableRows(cleaned))
        {
            if (TryExtractFamiliar(row, isActiveHint: false, speciesById, itemIdByName, itemByDescId) is { } fam)
                MergeFamiliar(byId, fam);
        }

        if (byId.Count == 0 && !LooksLikeTerrariumPage(html))
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.Content, "KoL did not return a recognizable terrarium page.");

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
        var kind = KoLHtmlResponseClassifier.Classify(html);
        if (kind == KoLHtmlResponseKind.LoginPage)
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.LoginPage, "KoL returned a login page.");
        if (kind == KoLHtmlResponseKind.Empty)
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.Empty, "KoL returned an empty HTML response for equipment/outfits.");

        var selectMatch = OutfitSelectRegex().Match(html);
        if (!selectMatch.Success)
        {
            if (!LooksLikeEquipmentPage(html))
                throw new KoLHtmlResponseException(KoLHtmlResponseKind.Content, "KoL did not return a recognizable equipment/outfits page.");
            return Array.Empty<KoLAvailableOutfit>();
        }

        var body = selectMatch.Groups["body"].Value;
        var byId = new Dictionary<int, KoLAvailableOutfit>();
        var group = "";

        // KoL writes <select name=whichoutfit> and <option value=33>Name without quotes or closing tags: walk the tags in order
        // (optgroup / option) and take an option's text up to the next tag instead of waiting for </option>.
        foreach (Match token in OutfitTokenRegex().Matches(body))
        {
            if (token.Groups["og"].Success)
            {
                var groupLabel = OptgroupLabelRegex().Match(token.Groups["ogattrs"].Value);
                group = CleanText(groupLabel.Success
                    ? (groupLabel.Groups["dq"].Success ? groupLabel.Groups["dq"].Value : groupLabel.Groups["sq"].Success ? groupLabel.Groups["sq"].Value : groupLabel.Groups["bare"].Value)
                    : "");
                continue;
            }
            if (token.Groups["ogend"].Success)
            {
                group = "";
                continue;
            }

            // "Automatic Outfits" (Your Previous Outfit, ...) are no owned outfits; their ids would collide with custom ones.
            if (group.Contains("Automatic", StringComparison.OrdinalIgnoreCase)) continue;

            var attrs = token.Groups["attrs"].Value;
            var valueMatch = ValueAttrRegex().Match(attrs);
            if (!valueMatch.Success) continue;

            var rawValue = (valueMatch.Groups["dq"].Success ? valueMatch.Groups["dq"].Value
                : valueMatch.Groups["sq"].Success ? valueMatch.Groups["sq"].Value
                : valueMatch.Groups["bare"].Value).Trim();

            if (!int.TryParse(rawValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) || id == 0)
                continue;

            var isCustom = id < 0;
            var label = CleanText(token.Groups["text"].Value);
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

    private static bool LooksLikeTerrariumPage(string html)
    {
        if (NonGearAdventurePageRegex().IsMatch(html) && !TerrariumStrongMarkerRegex().IsMatch(html))
            return false;
        return TerrariumContextRegex().IsMatch(html);
    }

    private static bool LooksLikeEquipmentPage(string html)
    {
        if (NonGearAdventurePageRegex().IsMatch(html) && !EquipmentStrongMarkerRegex().IsMatch(html))
            return false;
        return EquipmentContextRegex().IsMatch(html);
    }

    private static IEnumerable<string> EnumerateInnermostTableRows(string html)
    {
        var stack = new Stack<(int Start, bool HasChildRow)>();
        foreach (Match m in TrTagRegex().Matches(html))
        {
            if (!m.Value.StartsWith("</", StringComparison.Ordinal))
            {
                if (stack.Count > 0)
                {
                    var parent = stack.Pop();
                    stack.Push((parent.Start, true));
                }
                stack.Push((m.Index, false));
            }
            else if (stack.Count > 0)
            {
                var (start, hasChild) = stack.Pop();
                if (!hasChild)
                    yield return html.Substring(start, m.Index + m.Length - start);
            }
        }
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

        var normalizedQuery = NormalizeHtmlEntitiesInQueries(fragment);
        var isActive = isActiveHint
            || normalizedQuery.Contains("action=putback", StringComparison.OrdinalIgnoreCase)
            || normalizedQuery.Contains("name=putback", StringComparison.OrdinalIgnoreCase)
            || normalizedQuery.Contains("name=\"putback\"", StringComparison.OrdinalIgnoreCase)
            || normalizedQuery.Contains("value=\"putback\"", StringComparison.OrdinalIgnoreCase)
            || normalizedQuery.Contains("put back in terrarium", StringComparison.OrdinalIgnoreCase);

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
        var normalized = NormalizeHtmlEntitiesInQueries(fragment);

        foreach (var regex in new[] { FamOnClickRegex(), NewFamQueryRegex(), FamIdQueryRegex(), DataFamIdRegex() })
        {
            var match = regex.Match(normalized);
            if (match.Success && int.TryParse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                return id;
        }

        foreach (Match inputMatch in InputTagRegex().Matches(fragment))
        {
            var tag = inputMatch.Value;
            var name = ExtractAttr(tag, "name");
            if (!string.Equals(name, "newfam", StringComparison.OrdinalIgnoreCase)) continue;
            var val = ExtractAttr(tag, "value");
            if (int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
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
        var normalized = NormalizeHtmlEntitiesInQueries(fragment);

        // Strictly require an actually equipped familiar item marker (action=unequip);
        // never treat equip candidates (action=equip&whichitem=...) as already equipped.
        if (!UnequipActionRegex().IsMatch(normalized))
            return (null, null);

        // Narrow to the actual equipment block/cell containing action=unequip so unrelated links or equip actions are excluded.
        var scope = NormalizeHtmlEntitiesInQueries(ExtractEquipmentScope(fragment) ?? fragment);
        scope = EquipActionLinkRegex().Replace(scope, " ");

        int? itemId = null;
        string? itemName = null;

        // Pattern 1: descitem(...) with title/alt on <img> or inner text of <a>
        var imgDescMatch = DescItemImgRegex().Match(scope);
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
            var linkDescMatch = DescItemLinkRegex().Match(scope);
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

        // Pattern 2: explicit data-itemid inside the equipped item cell (never whichitem= from action=equip)
        var dataItemMatch = DataItemIdRegex().Match(scope);
        if (dataItemMatch.Success
            && int.TryParse(dataItemMatch.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId)
            && parsedId > 0)
        {
            itemId ??= parsedId;
        }

        // Pattern 3: <b>Item Name</b> right before action=unequip
        if (itemName is null)
        {
            var boldMatch = EquippedBoldBeforeUnequipRegex().Match(NormalizeHtmlEntitiesInQueries(scope));
            if (boldMatch.Success)
            {
                var candidate = CleanText(boldMatch.Groups["name"].Value);
                if (IsPlausibleEquippedItemName(candidate))
                    itemName = candidate;
            }
        }

        // Pattern 4: plain text in the <td> cell right before <a ... action=unequip> (e.g. Current Familiar: "astral pet sweater [unequip]")
        if (itemName is null)
        {
            var tdTextMatch = EquippedTdTextBeforeUnequipRegex().Match(NormalizeHtmlEntitiesInQueries(scope));
            if (tdTextMatch.Success)
            {
                var candidate = CleanText(tdTextMatch.Groups["name"].Value).Trim('(', ')', '[', ']', ' ');
                if (IsPlausibleEquippedItemName(candidate))
                    itemName = candidate;
            }
        }

        if (itemId is null && !string.IsNullOrWhiteSpace(itemName))
            itemId = itemIdByName?.Invoke(itemName);

        return (itemId, itemName);
    }

    private static string? ExtractEquipmentScope(string fragment)
    {
        // Current familiar layout: <table><tr><td>Equipment:</td>...action=unequip...</tr></table>
        foreach (var row in EnumerateInnermostTableRows(fragment))
        {
            var norm = NormalizeHtmlEntitiesInQueries(row);
            if (UnequipActionRegex().IsMatch(norm) && row.Contains("Equipment:", StringComparison.OrdinalIgnoreCase))
                return row;
        }

        // Terrarium row layout: individual <td> cell holding the equipped item icon/name + [unequip] link
        foreach (Match cell in TableCellRegex().Matches(fragment))
        {
            var norm = NormalizeHtmlEntitiesInQueries(cell.Value);
            if (UnequipActionRegex().IsMatch(norm))
                return cell.Value;
        }

        return null;
    }

    private static bool IsPlausibleEquippedItemName(string candidate)
        => !string.IsNullOrWhiteSpace(candidate)
            && !candidate.Equals("unequip", StringComparison.OrdinalIgnoreCase)
            && !candidate.Equals("Equipped:", StringComparison.OrdinalIgnoreCase)
            && !candidate.Equals("Equipment:", StringComparison.OrdinalIgnoreCase)
            && !candidate.Equals("None", StringComparison.OrdinalIgnoreCase)
            && !candidate.Equals("(", StringComparison.Ordinal)
            && !candidate.Equals(")", StringComparison.Ordinal);

    private static string NormalizeHtmlEntitiesInQueries(string html)
        => html.Contains("&amp;", StringComparison.OrdinalIgnoreCase)
            ? html.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
            : html;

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

    [GeneratedRegex(@"(?is)Current Familiar\s*:.*?(?=<hr\b|<b\b[^>]*>\s*Familiar Equipment\s*:|Your Familiar-Gro|Your Terrarium|<table\b[^>]*class\s*=\s*['""]?famlist|<tr\b[^>]*class\s*=\s*['""]?(?:famrow|frow)|$)", RegexOptions.CultureInvariant)]
    private static partial Regex CurrentFamiliarSectionRegex();

    [GeneratedRegex(@"(?is)</?tr\b[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex TrTagRegex();

    [GeneratedRegex(@"(?is)<td\b[^>]*>(?:(?!<td\b).)*?</td>", RegexOptions.CultureInvariant)]
    private static partial Regex TableCellRegex();

    [GeneratedRegex(@"(?is)<input\b[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex InputTagRegex();

    [GeneratedRegex(@"(?i)\bfam\s*\(\s*(?<id>\d+)\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex FamOnClickRegex();

    [GeneratedRegex(@"(?i)[?&]newfam=(?<id>\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex NewFamQueryRegex();

    [GeneratedRegex(@"(?i)[?&]famid=(?<id>\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex FamIdQueryRegex();

    [GeneratedRegex(@"(?i)\bdata-famid\s*=\s*['""]?(?<id>\d+)['""]?", RegexOptions.CultureInvariant)]
    private static partial Regex DataFamIdRegex();

    [GeneratedRegex(@"(?is)<b\b[^>]*>(?<name>[^<]{1,120})</b>\s*(?:<br\s*/?>\s*|,?\s*(?:the\s+)?)(?<weight>\d+)(?:-|\s+)pound\s+(?<species>[^<(\[]+)", RegexOptions.CultureInvariant)]
    private static partial Regex FamiliarIdentityRegex();

    [GeneratedRegex(@"(?i)(?<name>[^,:\r\n]{1,80}),\s*the\s+(?<weight>\d+)(?:-|\s+)pound\s+(?<species>[^(\[\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PlainFamiliarIdentityRegex();

    [GeneratedRegex(@"(?i)[?&]action=unequip\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnequipActionRegex();

    [GeneratedRegex(@"(?is)<a\b[^>]*[?&]action=equip\b[^>]*>.*?</a>", RegexOptions.CultureInvariant)]
    private static partial Regex EquipActionLinkRegex();

    [GeneratedRegex(@"(?is)<img\b[^>]*descitem\s*\(\s*['""]?(?<desc>\d+)['""]?\s*\)[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex DescItemImgRegex();

    [GeneratedRegex(@"(?is)<a\b[^>]*descitem\s*\(\s*['""]?(?<desc>\d+)['""]?\s*\)[^>]*>(?<text>.*?)</a>", RegexOptions.CultureInvariant)]
    private static partial Regex DescItemLinkRegex();

    [GeneratedRegex(@"(?i)\bdata-itemid\s*=\s*['""]?(?<id>\d+)['""]?", RegexOptions.CultureInvariant)]
    private static partial Regex DataItemIdRegex();

    [GeneratedRegex(@"(?is)<b\b[^>]*>(?<name>[^<]{1,120})</b>\s*(?:</[^>]+>\s*)*[\(\[]?\s*<a\b[^>]*[?&]action=unequip\b", RegexOptions.CultureInvariant)]
    private static partial Regex EquippedBoldBeforeUnequipRegex();

    [GeneratedRegex(@"(?is)<td\b[^>]*>(?<name>(?:(?!</?td\b|<a\b).){1,160}?)\s*(?:<font\b[^>]*>\s*)?[\(\[]?\s*<a\b[^>]*[?&]action=unequip\b", RegexOptions.CultureInvariant)]
    private static partial Regex EquippedTdTextBeforeUnequipRegex();

    // The select ends at </select>, or (a page cut short) at </form> or the end of the document.
    [GeneratedRegex(@"(?is)<select\b[^>]*\bname\s*=\s*(?:""whichoutfit""|'whichoutfit'|whichoutfit(?=[\s>/]))[^>]*>(?<body>.*?)(?:</select\s*>|</form\s*>|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex OutfitSelectRegex();

    // One token per <optgroup ...>, </optgroup> or <option ...>; an option's text runs up to the next tag of that kind (closing tag optional).
    [GeneratedRegex(@"(?is)<optgroup\b(?<ogattrs>[^>]*)>(?<og>)|(?<ogend></optgroup\s*>)|<option\b(?<attrs>[^>]*)>(?<text>.*?)(?=</option\s*>|<option\b|<optgroup\b|</optgroup\s*>|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex OutfitTokenRegex();

    [GeneratedRegex(@"(?i)\blabel\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<bare>[^\s>]+))", RegexOptions.CultureInvariant)]
    private static partial Regex OptgroupLabelRegex();

    [GeneratedRegex(@"(?i)\bvalue\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<bare>[^\s>]+))", RegexOptions.CultureInvariant)]
    private static partial Regex ValueAttrRegex();

    [GeneratedRegex(@"(?i)(?:Manage your Familiar|Current Familiar\s*:|Your Familiar-Gro|Your Terrarium|class\s*=\s*['""]?famlist|familiar\.php|don't have any familiars|no familiars in your terrarium)", RegexOptions.CultureInvariant)]
    private static partial Regex TerrariumContextRegex();

    [GeneratedRegex(@"(?i)(?:Manage your Familiar|Current Familiar\s*:|Your Familiar-Gro|Your Terrarium|class\s*=\s*['""]?famlist)", RegexOptions.CultureInvariant)]
    private static partial Regex TerrariumStrongMarkerRegex();

    [GeneratedRegex(@"(?i)(?:inv_equip\.php|Current Equipment|Your Equipment|Custom Outfits|whichoutfit|action=customoutfit|action=outfit)", RegexOptions.CultureInvariant)]
    private static partial Regex EquipmentContextRegex();

    [GeneratedRegex(@"(?i)(?:inv_equip\.php|Current Equipment|Custom Outfits|whichoutfit)", RegexOptions.CultureInvariant)]
    private static partial Regex EquipmentStrongMarkerRegex();

    [GeneratedRegex(@"(?i)(?:action\s*=\s*['""]?choice\.php|name\s*=\s*['""]?whichchoice|action\s*=\s*['""]?fight\.php|fight\.php\b|id\s*=\s*['""]?monname)", RegexOptions.CultureInvariant)]
    private static partial Regex NonGearAdventurePageRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
