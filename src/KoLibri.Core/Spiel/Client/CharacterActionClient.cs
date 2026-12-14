using System.Globalization;
using System.Net;
using KoLibri.Core.Basis;

namespace KoLibri.Core.Spiel;

public enum CharacterEquipmentSlot
{
    Hat, Weapon, Offhand, Container, Shirt, Pants, Accessory1, Accessory2, Accessory3
}

public abstract record CharacterAction;
public sealed record UseInventoryItem(int ItemId) : CharacterAction;
public sealed record EquipInventoryItem(int ItemId, CharacterEquipmentSlot Slot, bool DualWield = false) : CharacterAction;
public sealed record UnequipInventoryItem(CharacterEquipmentSlot Slot) : CharacterAction;
public sealed record WearCharacterOutfit(int OutfitId) : CharacterAction;
public sealed record SaveCharacterOutfit(string Name) : CharacterAction;
public sealed record SelectCharacterFamiliar(int FamiliarId) : CharacterAction;
public sealed record EquipCharacterFamiliar(int FamiliarId, int? ItemId) : CharacterAction;

public enum CharacterConsumableKind { Food, Drink, Spleen }

public sealed record ConsumeCharacterItem(
    int ItemId, CharacterConsumableKind Kind, int Quantity = 1) : CharacterAction;
public sealed record CastCharacterSkill(int SkillId, int Quantity = 1) : CharacterAction;
public sealed record RestAtCampground : CharacterAction;

public sealed record MoveClosetItem(int ItemId, int Quantity, bool IntoCloset) : CharacterAction;
public sealed record PullStorageItem(int ItemId, int Quantity) : CharacterAction;
public sealed record CombineCharacterItems(int OutputId, int FirstItemId, int SecondItemId) : CharacterAction;

public enum FriarBlessing { Food = 1, Familiar = 2, Booze = 3 }
public sealed record RequestFriarBlessing(FriarBlessing Blessing) : CharacterAction;
public sealed record PerformFriarRitual : CharacterAction;

public enum FriarsPageState { Unknown, CollectingItems, ReadyForRitual, RitualComplete }

public sealed record CharacterMoodRule(string EffectName, int SkillId, int ManaCost, int RenewAtTurns = 1);
public sealed record CharacterMoodResult(bool CastSubmitted, string Message, CharacterActionSnapshot Snapshot);

public sealed record CharacterStorageSnapshot(
    KoLStatusSnapshot Status, KoLInventorySnapshot Closet, KoLInventorySnapshot Storage);

public sealed record CharacterActionSnapshot(KoLStatusSnapshot Status, KoLInventorySnapshot Inventory)
{
    public string? RejectionReason { get; init; }

    /// <summary>First part of the page KoL answered with, tags stripped (for messages like "not enough soulsauce").</summary>
    public string? ResponseExcerpt { get; init; }

    /// <summary>True when KoL's POST response body carried an explicit success confirmation for the action.</summary>
    public bool ExplicitConfirmation { get; init; }

    /// <summary>Set when KoL neither rejected nor confirmed the action (for example an empty HTTP 200 body with an unverified slot).</summary>
    public string? UnclearReason { get; init; }
}

/// <summary>Outcome of a cast series: casts are sent one at a time and each is confirmed on its own.
/// <see cref="ConfirmedCount"/> is the number of casts with an observed effect; <see cref="Confirmed"/> is true only
/// when all <see cref="Requested"/> casts were confirmed. <see cref="Problem"/> is null only then.</summary>
public sealed record CharacterCastOutcome(
    CharacterActionSnapshot Before, CharacterActionSnapshot After, bool Confirmed, string? Problem)
{
    public int Requested { get; init; } = 1;
    public int ConfirmedCount { get; init; } = Confirmed ? 1 : 0;
}

/// <summary>The action POST got an answer from KoL but a later step failed (for example the follow-up status
/// read), so the action may well have happened. Never retry blindly: refresh and compare first.</summary>
public sealed class CharacterActionOutcomeUnknownException(CharacterAction action, Exception inner)
    : InvalidOperationException(
        "KoL accepted the request but reading the result back failed, so the action may have happened. " +
        "Refresh before repeating it (" + inner.Message + ").", inner)
{
    public CharacterAction Action { get; } = action;
}

/// <summary>Outcome of a rest series. Only rests with an observed effect are in <see cref="Rests"/>.</summary>
public sealed record CharacterRestOutcome(
    IReadOnlyList<(int Hp, int Mp)> Rests, int AdventuresSpent, string? Problem, bool Unclear = false)
{
    /// <summary>True when a status value was stale for at least one confirmed rest, so AdventuresSpent is a lower bound, not a reading.</summary>
    public bool AdventuresSpentUnknown { get; init; }
}

/// <summary>Submits one explicit character action and returns fresh account observations.</summary>
public sealed class CharacterActionClient
{
    private readonly HttpClient _http;
    private readonly KoLSecurityPolicy _security;
    private readonly KoLAccountReadClient _reader;
    private readonly string _passwordHash;

    public CharacterActionClient(HttpClient http, string passwordHash, KoLSecurityPolicy? security = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        _security = security ?? new KoLSecurityPolicy();
        _security.Validate();
        _security.EnsureAllowed(http.BaseAddress ?? throw new ArgumentException("A KoL base address is required.", nameof(http)));
        _http = http;
        _passwordHash = passwordHash;
        _reader = new KoLAccountReadClient(http, http.BaseAddress, securityPolicy: _security);
    }

    /// <summary>
    /// The response snapshot allows callers to verify the observed result.
    /// A failure after submission is indeterminate and must not be retried blindly.
    /// </summary>
    public async Task<CharacterActionSnapshot> ExecuteAsync(
        CharacterAction action, CancellationToken cancellationToken = default)
    {
        var (route, fields) = BuildRequest(action);
        var before = action is CombineCharacterItems
            ? await _reader.FetchInventoryAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false)
            : null;
        if (action is CombineCharacterItems combine && before is not null &&
            (before.IsStale || new[] { combine.FirstItemId, combine.SecondItemId }.GroupBy(id => id)
                .Any(group => CountItem(before, group.Key) < group.Count())))
            throw new InvalidOperationException("Fresh inventory does not contain the recipe ingredients.");
        fields["pwd"] = _passwordHash;
        var uri = new Uri(_http.BaseAddress!, route);
        _security.EnsureAllowed(uri, "Character action");
        using var body = new FormUrlEncodedContent(fields);
        using var response = await _http.PostAsync(uri, body, cancellationToken).ConfigureAwait(false);
        _security.EnsureResponseUri(uri, response.RequestMessage?.RequestUri);
        KoLHtmlResponseClassifier.ThrowIfLoginPage(response);
        if (response.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest)
        {
            var openKind = OpenChoiceRedirect.Classify(response);
            if (openKind != OpenChoiceKind.None)
            {
                var openReason = await DescribeOpenEncounterAsync(openKind, cancellationToken).ConfigureAwait(false);
                var openSnapshot = await ReadAfterActionAsync(action, cancellationToken).ConfigureAwait(false);
                return openSnapshot with { RejectionReason = openReason };
            }
            throw new InvalidOperationException("The character action returned a redirect. Refresh the account before trying again.");
        }
        response.EnsureSuccessStatusCode();
        var responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        KoLHtmlResponseClassifier.ThrowIfLoginPage(response, responseText);
        var snapshot = await ReadAfterActionAsync(action, cancellationToken).ConfigureAwait(false);
        var rejection = ObserveOpenEncounterInBody(responseText) ?? ObserveRejection(action, responseText);
        if (action is CombineCharacterItems craft && before is not null &&
            (snapshot.Inventory.IsStale || CountItem(snapshot.Inventory, craft.OutputId) <= CountItem(before, craft.OutputId)))
            rejection = "KoL did not confirm a crafted item in inventory.";
        var plain = System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(responseText, @"(?is)<(script|style).*?</\1>", " "), "<[^>]+>", " ");
        plain = System.Text.RegularExpressions.Regex.Replace(System.Net.WebUtility.HtmlDecode(plain), @"\s+", " ").Trim();
        var excerpt = plain.Length > 300 ? plain[..300] : plain;
        // KoL answers a refused action with HTTP 200 and a short error page. Show its exact text
        // instead of reporting a silent success.
        rejection ??= LooksLikeKoLError(plain) ? $"KoL rejected the action: \"{excerpt}\"" : null;
        var explicitConfirmation = rejection is null && HasExplicitConfirmation(action, responseText);
        var unclearReason = rejection is null
            ? ObserveUnclear(action, snapshot.Status, explicitConfirmation, excerpt)
            : null;
        return snapshot with
        {
            RejectionReason = rejection,
            ResponseExcerpt = excerpt,
            ExplicitConfirmation = explicitConfirmation,
            UnclearReason = unclearReason
        };
    }

    private async Task<CharacterActionSnapshot> ReadAfterActionAsync(CharacterAction action, CancellationToken cancellationToken)
    {
        try { return await ReadAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException
            or System.Text.Json.JsonException or TimeoutException or IOException or TaskCanceledException
            && KoLHtmlResponseClassifier.IsActionFailure(ex, cancellationToken))
        {
            throw new CharacterActionOutcomeUnknownException(action, ex);
        }
    }

    private async Task<string> DescribeOpenEncounterAsync(OpenChoiceKind kind, CancellationToken cancellationToken)
    {
        if (kind == OpenChoiceKind.Fight)
            return "A fight is open; finish it first.";
        try
        {
            using var choiceResponse = await _http.GetAsync(new Uri(_http.BaseAddress!, "choice.php"), cancellationToken).ConfigureAwait(false);
            if (choiceResponse.IsSuccessStatusCode)
            {
                var html = await choiceResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var parsed = OpenChoiceClient.Parse(html);
                if (parsed.Choice?.ChoiceId is { Length: > 0 } cid)
                    return $"A choice adventure is open ({cid}); finish it first.";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || ex is TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Fall back to the generic open-choice message when choice.php cannot be read.
        }
        return "A choice adventure is open; finish it first.";
    }

    private static string? ObserveOpenEncounterInBody(string responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText)) return null;
        if (OpenChoiceClient.LooksLikeChoicePage(responseText))
        {
            var parsed = OpenChoiceClient.Parse(responseText);
            return parsed.Choice?.ChoiceId is { Length: > 0 } cid
                ? $"A choice adventure is open ({cid}); finish it first."
                : "A choice adventure is open; finish it first.";
        }
        if (LooksLikeFightBody(responseText))
            return "A fight is open; finish it first.";
        return null;
    }

    private static bool LooksLikeFightBody(string html)
        => html.Contains("name=attack", StringComparison.OrdinalIgnoreCase)
            || html.Contains("value=\"attack\"", StringComparison.OrdinalIgnoreCase)
            || html.Contains("name=\"action\" value=\"attack\"", StringComparison.OrdinalIgnoreCase)
            || html.Contains("id=\"tack\"", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(html,
                @"(?i)\b(during a fight|in the middle of a (fight|combat)|you('re| are) in (a )?(fight|combat))\b");

    private static bool HasExplicitConfirmation(CharacterAction action, string response)
        => action switch
        {
            SaveCharacterOutfit => response.Contains("Your custom outfit has been saved", StringComparison.OrdinalIgnoreCase),
            EquipInventoryItem => response.Contains("You equip an item", StringComparison.OrdinalIgnoreCase)
                || response.Contains("Item equipped", StringComparison.OrdinalIgnoreCase)
                || response.Contains("equips an item", StringComparison.OrdinalIgnoreCase),
            UnequipInventoryItem => response.Contains("Item unequipped", StringComparison.OrdinalIgnoreCase)
                || response.Contains("You unequip", StringComparison.OrdinalIgnoreCase),
            EquipCharacterFamiliar fam => fam.ItemId is null
                ? response.Contains("Item unequipped", StringComparison.OrdinalIgnoreCase)
                    || response.Contains("You unequip", StringComparison.OrdinalIgnoreCase)
                : response.Contains("You equip", StringComparison.OrdinalIgnoreCase)
                    || response.Contains("Item equipped", StringComparison.OrdinalIgnoreCase)
                    || response.Contains("equips an item", StringComparison.OrdinalIgnoreCase),
            _ => false
        };

    private static string? ObserveUnclear(
        CharacterAction action, KoLStatusSnapshot afterStatus, bool explicitConfirmation, string excerpt)
    {
        var suffix = string.IsNullOrWhiteSpace(excerpt) ? "" : $" KoL said: \"{excerpt}\"";
        switch (action)
        {
            case SaveCharacterOutfit:
                return explicitConfirmation
                    ? null
                    : "KoL did not confirm that the custom outfit was saved." + suffix;
            case EquipInventoryItem equip:
                if (!afterStatus.IsStale && TryReadEquippedSlotId(afterStatus, SlotName(equip.Slot), out var wornId))
                {
                    if (wornId == equip.ItemId) return null;
                    return (wornId > 0
                        ? $"Item #{equip.ItemId} is not equipped in {equip.Slot} (slot still holds #{wornId})."
                        : $"Item #{equip.ItemId} is not equipped in {equip.Slot} (slot is empty).") + suffix;
                }
                return explicitConfirmation
                    ? null
                    : $"KoL did not confirm equipping item #{equip.ItemId} in {equip.Slot}." + suffix;
            case UnequipInventoryItem unequip:
                if (!afterStatus.IsStale && TryReadEquippedSlotId(afterStatus, SlotName(unequip.Slot), out var remainingId))
                {
                    if (remainingId == 0) return null;
                    return $"Slot {unequip.Slot} was not unequipped (slot still holds #{remainingId})." + suffix;
                }
                return explicitConfirmation
                    ? null
                    : $"KoL did not confirm unequipping {unequip.Slot}." + suffix;
            case EquipCharacterFamiliar fam:
                if (!afterStatus.IsStale
                    && string.Equals(afterStatus.FamiliarId, fam.FamiliarId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    && TryReadFamiliarEquippedId(afterStatus, out var famWornId))
                {
                    var expected = fam.ItemId ?? 0;
                    if (famWornId == expected) return null;
                    return expected == 0
                        ? $"Familiar #{fam.FamiliarId} item was not unequipped (slot still holds #{famWornId})." + suffix
                        : $"Item #{expected} is not equipped on familiar #{fam.FamiliarId} (slot holds {(famWornId > 0 ? $"#{famWornId}" : "nothing")})." + suffix;
                }
                return explicitConfirmation
                    ? null
                    : $"KoL did not confirm updating familiar #{fam.FamiliarId} equipment." + suffix;
            default:
                return null;
        }
    }

    private static bool TryReadEquippedSlotId(KoLStatusSnapshot status, string slotKey, out int itemId)
    {
        itemId = 0;
        if (status.Equipment.TryGetValue(slotKey, out var raw))
            return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out itemId);
        if (status.EquipmentKnown || status.Equipment.Count > 0)
            return true; // equipment map was reported and this slot is absent -> empty (0)
        return false;
    }

    private static bool TryReadFamiliarEquippedId(KoLStatusSnapshot status, out int itemId)
    {
        itemId = 0;
        if (status.Equipment.TryGetValue("familiarequip", out var raw) || status.Equipment.TryGetValue("familiar", out raw))
            return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out itemId);
        if (status.EquipmentKnown || status.Equipment.Count > 0)
            return true;
        return false;
    }

    private static bool LooksLikeKoLError(string plain)
        => plain.Length is > 0 and < 400 && System.Text.RegularExpressions.Regex.IsMatch(plain,
            @"(?i)\b(invalid|bad|wrong|missing)\b.{0,30}\b(pwd|password|hash|session)\b|\b(you|i) (can't|cannot|don't have|do not have|aren't|are not)\b|\bnot (a )?valid\b|\bno such\b|\bnot allowed\b|\byou need\b|\bsomething went wrong\b");

    private static int CountItem(KoLInventorySnapshot inventory, int id)
        => inventory.Items.Where(item => item.ItemId == id.ToString(CultureInfo.InvariantCulture))
            .Sum(item => item.Quantity);

    private static string? ObserveRejection(CharacterAction action, string response)
        => action switch
        {
            ConsumeCharacterItem { Kind: CharacterConsumableKind.Food }
                when response.Contains("too full", StringComparison.OrdinalIgnoreCase)
                => "KoL refused the food because you are too full.",
            ConsumeCharacterItem { Kind: CharacterConsumableKind.Drink }
                when response.Contains("too drunk", StringComparison.OrdinalIgnoreCase)
                => "KoL refused the drink because you are too drunk.",
            ConsumeCharacterItem { Kind: CharacterConsumableKind.Spleen }
                when response.Contains("rupture", StringComparison.OrdinalIgnoreCase)
                => "KoL refused the item because it would exceed your spleen limit.",
            CastCharacterSkill when System.Text.RegularExpressions.Regex.IsMatch(response,
                @"(?i)(don't|do not|doesn't) have enough (mana|mp|soulsauce|soul sauce)|not enough (mana|mp|soulsauce|soul sauce)")
                => "KoL refused the cast: not enough mana or soulsauce.",
            CastCharacterSkill when response.Contains("You can't cast", StringComparison.OrdinalIgnoreCase)
                || response.Contains("don't have that skill", StringComparison.OrdinalIgnoreCase)
                => "KoL refused the cast: the skill is not castable right now.",
            RestAtCampground when System.Text.RegularExpressions.Regex.IsMatch(response,
                @"(?i)(don't|do not) have (enough|any) adventures|no (more )?free rests|can't rest")
                => "KoL refused the rest (no adventures left for a costly rest, or resting is not possible).",
            UseInventoryItem when System.Text.RegularExpressions.Regex.IsMatch(response,
                @"(?i)you (can't|cannot|may not|are unable to) (use|do that)|you (don't|do not) (have|own) (that|any|one|enough)|nothing happens|can only (be )?used? (once|\d+)|already (used|have)")
                => "KoL refused to use the item.",
            RequestFriarBlessing when response.Contains("one of those per day", StringComparison.OrdinalIgnoreCase)
                => "KoL reports that today's Friar blessing has already been used.",
            SaveCharacterOutfit when System.Text.RegularExpressions.Regex.IsMatch(response,
                @"(?i)you (can't|cannot|must|aren't|are not) (save|name|wearing|enter)|already (have|exists)|not wearing any|invalid outfit|no equipment")
                => "KoL refused to save the custom outfit.",
            EquipInventoryItem when System.Text.RegularExpressions.Regex.IsMatch(response,
                @"(?i)you (can't|cannot|may not|aren't|are not|don't|do not) (equip|wear|have|meet|hold)|already wearing|not an equippable|isn't equipment|doesn't look like|too weak|you need (more|at least|a )")
                => "KoL refused to equip the item.",
            UnequipInventoryItem when System.Text.RegularExpressions.Regex.IsMatch(response,
                @"(?i)you (can't|cannot|aren't|are not) (unequip|remove|wearing)|not wearing anything|nothing equipped|invalid slot")
                => "KoL refused to unequip the slot.",
            EquipCharacterFamiliar when System.Text.RegularExpressions.Regex.IsMatch(response,
                @"(?i)don't have a familiar|isn't familiar equipment|isn't actually using|can't equip|cannot equip|you (don't|do not) have the item|not a valid familiar")
                => "KoL refused to change the familiar's equipment.",
            _ => null
        };

    private static string Excerpt(CharacterActionSnapshot s)
        => string.IsNullOrWhiteSpace(s.ResponseExcerpt) ? "" : $" KoL said: \"{s.ResponseExcerpt}\"";

    private static readonly System.Text.RegularExpressions.Regex CastSaid =
        new(@"(?i)you gain|you acquire an effect", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RestSaid = new(
        @"(?i)\byou (rest|relax|take a rest|lie down|sleep|feel (much |a lot )?(better|rested|refreshed))|(you|have) [\d,]+ (free )?rests? (remaining|left|today)|[\d,]+ free rests?",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Casts a skill <paramref name="times"/> times, one request per cast, and confirms each cast on its own:
    /// KoL's refusal text, or MP/HP/adventures having changed, or its "You gain" / "You acquire an effect" answer.
    /// The series stops at the first unconfirmed cast; <see cref="CharacterCastOutcome.ConfirmedCount"/> is the
    /// number of casts that were actually observed.
    /// </summary>
    public async Task<CharacterCastOutcome> CastAsync(int skillId, int times, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        var first = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var previous = first;
        var last = first;
        var confirmed = 0;
        string? problem = null;
        for (var i = 0; i < times; i++)
        {
            CharacterActionSnapshot after;
            var cast = new CastCharacterSkill(skillId, 1);
            try
            {
                after = await ExecuteAsync(cast, cancellationToken).ConfigureAwait(false);
                if (after.Status.IsStale && after.RejectionReason is null && !CastSaid.IsMatch(after.ResponseExcerpt ?? ""))
                    throw new CharacterActionOutcomeUnknownException(cast, new InvalidOperationException("KoL status is stale."));
            }
            catch (CharacterActionOutcomeUnknownException unknown) when (confirmed > 0)
            {
                problem = unknown.Message;
                break;
            }
            last = after;
            if (after.RejectionReason is { } refused) { problem = refused + Excerpt(after); break; }
            var said = CastSaid.IsMatch(after.ResponseExcerpt ?? "");
            var changed = !after.Status.IsStale && !previous.Status.IsStale &&
                (after.Status.CurrentMp != previous.Status.CurrentMp || after.Status.CurrentHp != previous.Status.CurrentHp
                 || after.Status.Adventures != previous.Status.Adventures);
            if (!(said || changed))
            {
                problem = "KoL did not confirm the cast: MP and HP are unchanged." + Excerpt(after);
                break;
            }
            confirmed++;
            previous = after;
        }
        if (problem is not null && times > 1)
            problem = $"Confirmed {confirmed} of {times} casts. {problem}";
        return new(first, last, problem is null, problem) { Requested = times, ConfirmedCount = confirmed };
    }

    /// <summary>A rest is confirmed by changed HP, MP or adventures, or by KoL's own rest answer
    /// (a free rest at full HP and MP changes nothing else).</summary>
    public static bool ConfirmsRest(CharacterActionSnapshot before, CharacterActionSnapshot after)
    {
        var changed = !after.Status.IsStale && !before.Status.IsStale &&
            (after.Status.CurrentHp != before.Status.CurrentHp || after.Status.CurrentMp != before.Status.CurrentMp
             || after.Status.Adventures != before.Status.Adventures);
        return changed || RestSaid.IsMatch(after.ResponseExcerpt ?? "");
    }

    /// <summary>
    /// Rests up to <paramref name="times"/> times. A rest is confirmed by changed HP, MP or adventures or by KoL's
    /// own rest answer (a free rest at full HP and MP changes nothing else). A refused or unconfirmed rest ends the series.
    /// </summary>
    public async Task<CharacterRestOutcome> RestAsync(int times, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        var current = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var seen = new List<(int, int)>();
        var spent = 0;
        string? problem = null;
        var unclear = false;
        var costUnknown = false;
        for (var i = 0; i < times; i++)
        {
            CharacterActionSnapshot after;
            try { after = await ExecuteAsync(new RestAtCampground(), cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (KoLHtmlResponseClassifier.IsActionFailure(e, cancellationToken))
            {
                // Rests confirmed so far stay in the result; this one was possibly sent, so it is unclear, and
                // the remaining ones are not started.
                problem = $"The answer to a rest was lost ({e.Message}); check the account before resting again.";
                unclear = true;
                break;
            }
            if (after.RejectionReason is { } refused) { problem = refused + Excerpt(after); break; }
            if (!ConfirmsRest(current, after))
            {
                problem = "KoL did not confirm the rest: HP, MP and adventures are unchanged." + Excerpt(after);
                break;
            }
            if (!after.Status.IsStale && !current.Status.IsStale && after.Status.AdventuresKnown && current.Status.AdventuresKnown)
                spent += Math.Max(0, current.Status.Adventures - after.Status.Adventures);
            else costUnknown = true;
            seen.Add((after.Status.CurrentHp, after.Status.CurrentMp));
            current = after;
        }
        return new(seen, spent, problem, unclear) { AdventuresSpentUnknown = costUnknown };
    }

    public async Task<CharacterActionSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        var status = await _reader.FetchStatusAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        var inventory = await _reader.FetchInventoryAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        return new CharacterActionSnapshot(status, inventory);
    }

    public async Task<CharacterMoodResult> EnsureEffectAsync(
        CharacterMoodRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.EffectName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rule.SkillId);
        ArgumentOutOfRangeException.ThrowIfNegative(rule.ManaCost);
        ArgumentOutOfRangeException.ThrowIfNegative(rule.RenewAtTurns);
        var before = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var duration = EffectTurns(before.Status, rule.EffectName);
        if (before.Status.IsStale || before.Inventory.IsStale)
            return new(false, "Refresh character state before renewing this effect.", before);
        if (duration is null && before.Status.Effects.Contains(rule.EffectName, StringComparer.OrdinalIgnoreCase))
            return new(false, "The effect is present but its duration is unknown.", before);
        if (duration > rule.RenewAtTurns)
            return new(false, $"The effect still has {duration} turns remaining.", before);
        if (before.Status.CurrentMp < rule.ManaCost)
            return new(false, $"Need {rule.ManaCost} MP to renew {rule.EffectName}.", before);

        var after = await ExecuteAsync(new CastCharacterSkill(rule.SkillId), cancellationToken).ConfigureAwait(false);
        var refreshedDuration = EffectTurns(after.Status, rule.EffectName);
        var confirmed = !after.Status.IsStale && refreshedDuration > (duration ?? 0);
        return new(true, confirmed ? $"{rule.EffectName} renewed for {refreshedDuration} turns."
            : $"KoL did not confirm that {rule.EffectName} was renewed.", after);
    }

    private static int? EffectTurns(KoLStatusSnapshot status, string effectName)
        => status.TimedEffects.FirstOrDefault(effect =>
            string.Equals(effect.Name, effectName, StringComparison.OrdinalIgnoreCase))?.TurnsRemaining;

    public async Task<FriarsPageState> ReadFriarsAsync(CancellationToken cancellationToken = default)
    {
        var html = await _reader.FetchFriarsPageAsync(cancellationToken).ConfigureAwait(false);
        if (KoLHtmlResponseClassifier.Classify(html) == KoLHtmlResponseKind.LoginPage)
            throw new KoLHtmlResponseException(KoLHtmlResponseKind.LoginPage, "KoL returned a login page.");
        if (html.Contains("You've got all three of the ritual items", StringComparison.OrdinalIgnoreCase))
            return FriarsPageState.ReadyForRitual;
        if (html.Contains("action=buffs", StringComparison.OrdinalIgnoreCase)
            || html.Contains("good at blessings", StringComparison.OrdinalIgnoreCase))
            return FriarsPageState.RitualComplete;
        if (html.Contains("ritual items yet", StringComparison.OrdinalIgnoreCase)
            || html.Contains("We were performing a ritual", StringComparison.OrdinalIgnoreCase))
            return FriarsPageState.CollectingItems;
        return FriarsPageState.Unknown;
    }

    public async Task<CharacterStorageSnapshot> ReadStorageAsync(CancellationToken cancellationToken = default)
    {
        var status = await _reader.FetchStatusAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        var closet = await _reader.FetchClosetAsync(cancellationToken).ConfigureAwait(false);
        var storage = await _reader.FetchStorageAsync(cancellationToken).ConfigureAwait(false);
        return new CharacterStorageSnapshot(status, closet, storage);
    }

    private static (string Route, Dictionary<string, string> Fields) BuildRequest(CharacterAction action)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["ajax"] = "1" };
        switch (action)
        {
            case UseInventoryItem use:
                fields["which"] = "3";
                fields["whichitem"] = PositiveId(use.ItemId);
                return ("inv_use.php", fields);
            case PerformFriarRitual:
                fields.Remove("ajax");
                fields["action"] = "ritual";
                return ("friars.php", fields);
            case RequestFriarBlessing blessing:
                if (!Enum.IsDefined(blessing.Blessing)) throw new ArgumentOutOfRangeException(nameof(action));
                fields.Remove("ajax");
                fields["action"] = "buffs";
                fields["bro"] = PositiveId((int)blessing.Blessing);
                return ("friars.php", fields);
            case CombineCharacterItems combine:
                PositiveId(combine.OutputId);
                fields["action"] = "craft";
                fields["mode"] = "combine";
                fields["a"] = PositiveId(combine.FirstItemId);
                fields["b"] = PositiveId(combine.SecondItemId);
                fields["qty"] = "1";
                return ("craft.php", fields);
            case MoveClosetItem move:
                fields["action"] = move.IntoCloset ? "closetpush" : "closetpull";
                fields["whichitem"] = PositiveId(move.ItemId);
                fields["qty"] = PositiveId(move.Quantity);
                return ("inventory.php", fields);
            case PullStorageItem pull:
                fields["action"] = "pull";
                fields["whichitem1"] = PositiveId(pull.ItemId);
                fields["howmany1"] = PositiveId(pull.Quantity);
                return ("storage.php", fields);
            case ConsumeCharacterItem consume:
                // KoL's inv_eat/inv_booze/inv_spleen pages are addressed with which=1 (inventory) like KoLmafia sends it.
                fields["which"] = "1";
                fields["whichitem"] = PositiveId(consume.ItemId);
                fields["quantity"] = PositiveId(consume.Quantity);
                return (consume.Kind switch
                {
                    CharacterConsumableKind.Food => "inv_eat.php",
                    CharacterConsumableKind.Drink => "inv_booze.php",
                    CharacterConsumableKind.Spleen => "inv_spleen.php",
                    _ => throw new ArgumentOutOfRangeException(nameof(action))
                }, fields);
            case CastCharacterSkill cast:
                fields["action"] = "Skillz";
                fields["whichskill"] = PositiveId(cast.SkillId);
                fields["quantity"] = PositiveId(cast.Quantity);
                return ("runskillz.php", fields);
            case RestAtCampground:
                fields.Remove("ajax");
                fields["action"] = "rest";
                return ("campground.php", fields);
            case EquipInventoryItem equip:
                fields["which"] = "2";
                var slot = SlotName(equip.Slot);
                if (equip.DualWield && equip.Slot != CharacterEquipmentSlot.Offhand)
                    throw new ArgumentException("Dual wield requires the offhand slot.", nameof(action));
                fields["action"] = equip.DualWield ? "dualwield" : "equip";
                fields["whichitem"] = PositiveId(equip.ItemId);
                if (slot.StartsWith("acc", StringComparison.Ordinal)) fields["slot"] = slot[3..];
                return ("inv_equip.php", fields);
            case UnequipInventoryItem unequip:
                fields["which"] = "2";
                fields["action"] = "unequip";
                fields["type"] = SlotName(unequip.Slot);
                return ("inv_equip.php", fields);
            case WearCharacterOutfit outfit:
                ArgumentOutOfRangeException.ThrowIfZero(outfit.OutfitId);
                fields["which"] = "2";
                fields["action"] = "outfit";
                fields["whichoutfit"] = outfit.OutfitId.ToString(CultureInfo.InvariantCulture);
                return ("inv_equip.php", fields);
            case SaveCharacterOutfit saveOutfit:
                ArgumentException.ThrowIfNullOrWhiteSpace(saveOutfit.Name);
                fields["which"] = "2";
                fields["action"] = "customoutfit";
                fields["outfitname"] = saveOutfit.Name.Trim();
                return ("inv_equip.php", fields);
            case SelectCharacterFamiliar familiar:
                fields["action"] = "newfam";
                fields["newfam"] = PositiveId(familiar.FamiliarId);
                return ("familiar.php", fields);
            case EquipCharacterFamiliar familiarEquipment:
                fields["action"] = familiarEquipment.ItemId is null ? "unequip" : "equip";
                fields[familiarEquipment.ItemId is null ? "famid" : "whichfam"] = PositiveId(familiarEquipment.FamiliarId);
                if (familiarEquipment.ItemId is { } item) fields["whichitem"] = PositiveId(item);
                return ("familiar.php", fields);
            default:
                throw new ArgumentException("Unknown character action.", nameof(action));
        }
    }

    private static string PositiveId(int id)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        return id.ToString(CultureInfo.InvariantCulture);
    }

    public static string SlotName(CharacterEquipmentSlot slot) => slot switch
    {
        CharacterEquipmentSlot.Hat => "hat",
        CharacterEquipmentSlot.Weapon => "weapon",
        CharacterEquipmentSlot.Offhand => "offhand",
        CharacterEquipmentSlot.Container => "container",
        CharacterEquipmentSlot.Shirt => "shirt",
        CharacterEquipmentSlot.Pants => "pants",
        CharacterEquipmentSlot.Accessory1 => "acc1",
        CharacterEquipmentSlot.Accessory2 => "acc2",
        CharacterEquipmentSlot.Accessory3 => "acc3",
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };
}
