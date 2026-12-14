using System.Text.RegularExpressions;
using KoLibri.Internal;
using CoreBasis = KoLibri.Core.Basis;
using CoreSpiel = KoLibri.Core.Spiel;

namespace KoLibri
{
    public enum ConsumeKind { Eat, Drink, Chew }

    public sealed class CharacterActions
    {
        /// <summary>Items that stay in the inventory when used (cheap toaster, Infinite BACON machine).</summary>
        private static readonly IReadOnlySet<int> ReusableItemIds = new HashSet<int> { 637, 9025 };

        private readonly KolibriSession _session;

        internal CharacterActions(KolibriSession session) => _session = session;

        public async Task<Status> GetStatusAsync(bool refresh = false, CancellationToken cancellationToken = default)
        {
            if (refresh) return await _session.StatusAsync(cancellationToken).ConfigureAwait(false);
            var snapshot = await _session.ReadAsync(r => r.FetchStatusAsync(false, cancellationToken), cancellationToken).ConfigureAwait(false);
            return Mapping.ToStatus(snapshot, _session.Client.Data);
        }

        public Task<ActionResult> UseAsync(ItemRef item, int quantity = 1, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(quantity, 1);
            var action = Guarded(GuardedActionKind.Use, $"use {quantity} x item {item.Id}", item, quantity);
            return _session.GuardAsync(action, async () =>
            {
                var actions = await OpenAsync(cancellationToken).ConfigureAwait(false);
                var start = await _session.ActAsync(() => actions.ReadAsync(cancellationToken)).ConfigureAwait(false);
                var reusable = ReusableItemIds.Contains(item.Id);
                var current = Count(start.Inventory, item.Id);
                var last = start;
                var used = 0;
                string? rejection = null;
                try
                {
                    for (var i = 0; i < quantity; i++)
                    {
                        var result = await _session.ActAsync(() => actions.ExecuteAsync(new CoreSpiel.UseInventoryItem(item.Id), cancellationToken)).ConfigureAwait(false);
                        last = result;
                        if (result.RejectionReason is not null) { rejection = result.RejectionReason; break; }
                        // A reusable item keeps its stock: KoL accepting the request (no refusal text) is the evidence.
                        if (reusable && !result.Inventory.IsStale) { used++; continue; }
                        var after = result.Inventory.IsStale ? current : Count(result.Inventory, item.Id);
                        if (after >= current) { rejection = "KoL did not confirm the use."; break; }
                        used++;
                        current = after;
                    }
                }
                catch (CoreSpiel.CharacterActionOutcomeUnknownException unknown)
                {
                    return Unclear(unknown.Message, used, start);
                }
                return Result(used, quantity, rejection, start, last, ItemSource.Use);
            }, Succeeded, cancellationToken);
        }

        /// <summary>Prüft Organ-Platz vor dem Request; zu volle Organe ergeben ActionResult mit Rejection, keinen Request.</summary>
        public Task<ActionResult> ConsumeAsync(ItemRef item, ConsumeKind kind, int quantity = 1, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(quantity, 1);
            var action = Guarded(GuardedActionKind.Consume, $"{kind.ToString().ToLowerInvariant()} {quantity} x item {item.Id}", item, quantity);
            return _session.GuardAsync(action, async () =>
            {
                var actions = await OpenAsync(cancellationToken).ConfigureAwait(false);
                var start = await _session.ActAsync(() => actions.ReadAsync(cancellationToken)).ConfigureAwait(false);
                if (OrganRefusal(start.Status, item, kind, quantity) is { } full)
                    return new ActionResult(ActionStatus.Rejected, 0, full, null) { Before = ToStatus(start.Status), After = ToStatus(start.Status) };
                var before = Count(start.Inventory, item.Id);
                CoreSpiel.CharacterActionSnapshot result;
                try
                {
                    result = await _session.ActAsync(() => actions.ExecuteAsync(
                        new CoreSpiel.ConsumeCharacterItem(item.Id, CoreKind(kind), quantity), cancellationToken)).ConfigureAwait(false);
                }
                catch (CoreSpiel.CharacterActionOutcomeUnknownException unknown)
                {
                    return Unclear(unknown.Message, 0, start);
                }
                var after = result.Inventory.IsStale ? before : Count(result.Inventory, item.Id);
                var consumed = Math.Max(0, before - after);
                var rejection = result.RejectionReason ?? (consumed < quantity ? "KoL did not confirm all of it." : null);
                return Result(consumed, quantity, rejection, start, result, ItemSource.Use);
            }, Succeeded, cancellationToken);
        }

        public Task<ActionResult> CastAsync(SkillRef skill, int times = 1, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
            var action = Guarded(GuardedActionKind.Cast, $"cast skill {skill.Id} x{times}", null, times);
            return _session.GuardAsync(action, async () =>
            {
                var actions = await OpenAsync(cancellationToken).ConfigureAwait(false);
                // One cast per request, so the confirmed count is real.
                try
                {
                    var outcome = await _session.ActAsync(() => actions.CastAsync(skill.Id, times, cancellationToken)).ConfigureAwait(false);
                    return Result(outcome.ConfirmedCount, times, outcome.Problem, outcome.Before, outcome.After, ItemSource.Other);
                }
                catch (CoreSpiel.CharacterActionOutcomeUnknownException unknown)
                {
                    return new ActionResult(ActionStatus.Unclear, 0, unknown.Message, null);
                }
            }, Succeeded, cancellationToken);
        }

        // KoL marks the dwelling icon with _free when the next campground rest is free.
        private static readonly Regex FreeRestIcon = new(
            @"<img\b[^>]*\s+src\s*=\s*['""]?[^\s'""<>]*/rest[\da-z](?:tp)?_free\.gif(?=[\s'"">])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal Task<IDisposable> LockRestAsync(CancellationToken cancellationToken)
            => _session.Daily.LockActionAsync("recovery-rest", cancellationToken);

        internal async Task<bool> HasFreeRestAsync(CancellationToken cancellationToken)
        {
            var campground = await _session.GetPageAsync("campground.php", cancellationToken: cancellationToken).ConfigureAwait(false);
            return campground.Url.AbsolutePath.EndsWith("/campground.php", StringComparison.OrdinalIgnoreCase)
                && FreeRestIcon.IsMatch(campground.Html);
        }

        public async Task<ActionResult> RestAsync(int times = 1, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
            using var restLock = await LockRestAsync(cancellationToken).ConfigureAwait(false);
            return await RestLockedAsync(times, cancellationToken).ConfigureAwait(false);
        }

        internal Task<ActionResult> RestLockedAsync(int times, CancellationToken cancellationToken)
        {
            var action = Guarded(GuardedActionKind.Rest, $"rest x{times}", null, times);
            return _session.GuardAsync(action, async () =>
            {
                var actions = await OpenAsync(cancellationToken).ConfigureAwait(false);
                var before = await _session.ActAsync(() => actions.ReadAsync(cancellationToken)).ConfigureAwait(false);
                var outcome = await _session.ActAsync(() => actions.RestAsync(times, cancellationToken)).ConfigureAwait(false);
                var done = outcome.Rests.Count;
                var after = await _session.ActAsync(() => actions.ReadAsync(cancellationToken)).ConfigureAwait(false);
                if (outcome.Unclear)
                    return new ActionResult(ActionStatus.Unclear, done, outcome.Problem, null) { Before = ToStatus(before.Status), After = ToStatus(after.Status) };
                return Result(done, times, outcome.Problem, before, after, ItemSource.Other);
            }, Succeeded, cancellationToken);
        }

        public async Task<ActionResult> EquipAsync(ItemRef item, EquipSlot? slot = null, CancellationToken cancellationToken = default)
            => (await EquipWithSlotAsync(item, slot, cancellationToken).ConfigureAwait(false)).Result;

        internal async Task<(ActionResult Result, EquipSlot Slot)> EquipWithSlotAsync(ItemRef item, EquipSlot? slot = null, CancellationToken cancellationToken = default)
        {
            var info = _session.Client.Data.Item(item);
            var inferred = info?.Slot
                ?? (info is not null && GameData.AllowedSlotsFor(info.PrimaryUses).Contains(EquipSlot.Familiar) ? EquipSlot.Familiar : (EquipSlot?)null);
            var target = slot ?? inferred
                ?? throw new ArgumentException($"The slot of item {item.Id} is unknown; pass it explicitly.", nameof(slot));
            if (!_session.Client.Data.TryValidateSlot(item, target, out var slotError))
                throw new ArgumentException(slotError, nameof(slot));
            var autoAccessory = slot is null && target == EquipSlot.Accessory1;
            var chosen = target;
            var result = await SimpleAsync(GuardedActionKind.Equip, $"equip item {item.Id} ({target})", item, (actions, status) =>
            {
                if (autoAccessory)
                    chosen = PickFreeAccessorySlot(status);
                return Task.FromResult<CoreSpiel.CharacterAction>(chosen == EquipSlot.Familiar
                    ? new CoreSpiel.EquipCharacterFamiliar(status.FamiliarId is { } id && int.TryParse(id, out var fam) ? fam
                        : throw new KolibriException("No familiar is active; nothing was equipped."), item.Id)
                    : new CoreSpiel.EquipInventoryItem(item.Id, Mapping.ToCoreSlot(chosen)));
            }, cancellationToken).ConfigureAwait(false);
            return (result, chosen);
        }

        private static EquipSlot PickFreeAccessorySlot(CoreSpiel.KoLStatusSnapshot status)
        {
            if (!status.EquipmentKnown && status.Equipment.Count == 0)
                return EquipSlot.Accessory1;
            foreach (var (key, slot) in new[] { ("acc1", EquipSlot.Accessory1), ("acc2", EquipSlot.Accessory2), ("acc3", EquipSlot.Accessory3) })
            {
                if (!status.Equipment.TryGetValue(key, out var raw)
                    || !int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var worn)
                    || worn <= 0)
                    return slot;
            }
            return EquipSlot.Accessory1;
        }

        public Task<ActionResult> UnequipAsync(EquipSlot slot, CancellationToken cancellationToken = default)
            => SimpleAsync(GuardedActionKind.Equip, $"unequip {slot}", null, async (actions, status) =>
                slot == EquipSlot.Familiar
                    ? new CoreSpiel.EquipCharacterFamiliar(status.FamiliarId is { } id && int.TryParse(id, out var fam) ? fam
                        : throw new KolibriException("No familiar is active; nothing was changed."), null)
                    : new CoreSpiel.UnequipInventoryItem(Mapping.ToCoreSlot(slot)), cancellationToken);

        public Task<ActionResult> WearOutfitAsync(int outfitId, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfZero(outfitId);
            return SimpleAsync(GuardedActionKind.Equip, $"wear outfit {outfitId}", null,
                (_, _) => Task.FromResult<CoreSpiel.CharacterAction>(new CoreSpiel.WearCharacterOutfit(outfitId)), cancellationToken);
        }

        public Task<ActionResult> SaveOutfitAsync(string name, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var trimmed = name.Trim();
            return SimpleAsync(GuardedActionKind.Equip, $"save outfit \"{trimmed}\"", null,
                (_, _) => Task.FromResult<CoreSpiel.CharacterAction>(new CoreSpiel.SaveCharacterOutfit(trimmed)), cancellationToken);
        }

        public Task<ActionResult> SetFamiliarAsync(int familiarId, CancellationToken cancellationToken = default)
            => SimpleAsync(GuardedActionKind.Equip, $"take familiar {familiarId}", null,
                (_, _) => Task.FromResult<CoreSpiel.CharacterAction>(new CoreSpiel.SelectCharacterFamiliar(familiarId)), cancellationToken);

        public async Task<IReadOnlyList<OwnedFamiliar>> GetFamiliarsAsync(CancellationToken cancellationToken = default)
        {
            var data = _session.Client.Data;
            var parsed = await ReadGearPageAsync(
                () => _session.GetPageAsync("familiar.php", cancellationToken: cancellationToken),
                html => CoreSpiel.KoLGearPageParser.ParseFamiliars(
                    html,
                    speciesById: id => data.FamiliarSpecies(id),
                    itemIdByName: name => data.FindItem(name)?.Item.Id,
                    itemByDescId: descId => data.FindItemByDescId(descId))).ConfigureAwait(false);
            return parsed.Select(f => new OwnedFamiliar(
                f.FamiliarId, f.Species, f.CustomName, f.Weight, f.EquippedItemId, f.EquippedItemName, f.IsActive)).ToArray();
        }

        public async Task<IReadOnlyList<AvailableOutfit>> GetOutfitsAsync(CancellationToken cancellationToken = default)
        {
            var data = _session.Client.Data;
            var parsed = await ReadGearPageAsync(
                () => _session.GetPageAsync(
                    "inventory.php",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["which"] = "2" },
                    cancellationToken: cancellationToken),
                html => CoreSpiel.KoLGearPageParser.ParseOutfits(html, outfitNameById: id => data.OutfitName(id))).ConfigureAwait(false);
            return parsed.Select(o => new AvailableOutfit(o.OutfitId, o.Name, o.IsCustom)).ToArray();
        }

        /// <summary>
        /// Reads a gear page and parses it. KoL sometimes answers a plain GET with another page (seen live once for
        /// inventory.php?which=2 while the next read was fine), so a page that is neither login nor empty but not
        /// recognizable is fetched once more. If the second answer is still foreign, the error names its title.
        /// </summary>
        private static async Task<T> ReadGearPageAsync<T>(Func<Task<Page>> read, Func<string, T> parse)
        {
            var first = await read().ConfigureAwait(false);
            try
            {
                return parse(first.Html);
            }
            catch (CoreBasis.KoLHtmlResponseException exception) when (exception.Kind == CoreBasis.KoLHtmlResponseKind.Content)
            {
                var second = await read().ConfigureAwait(false);
                try
                {
                    return parse(second.Html);
                }
                catch (CoreBasis.KoLHtmlResponseException again) when (again.Kind == CoreBasis.KoLHtmlResponseKind.Content)
                {
                    throw new CoreBasis.KoLHtmlResponseException(again.Kind,
                        $"{again.Message} Read twice; the second answer was {DescribePage(second.Html)}.");
                }
            }
        }

        private static string DescribePage(string html)
        {
            var title = Regex.Match(html ?? "", @"(?is)<title\b[^>]*>(?<t>.*?)</title>");
            var text = title.Success ? System.Net.WebUtility.HtmlDecode(title.Groups["t"].Value).Trim() : "";
            if (text.Length > 80) text = text[..80];
            return text.Length > 0 ? $"a page titled '{text}' ({(html ?? "").Length} chars)" : $"an untitled page ({(html ?? "").Length} chars)";
        }

        // ------------------------------------------------------------------ helpers

        private Task<ActionResult> SimpleAsync(GuardedActionKind kind, string summary, ItemRef? item,
            Func<CoreSpiel.CharacterActionClient, CoreSpiel.KoLStatusSnapshot, Task<CoreSpiel.CharacterAction>> build, CancellationToken cancellationToken)
        {
            var action = Guarded(kind, summary, item, 1);
            return _session.GuardAsync(action, async () =>
            {
                var actions = await OpenAsync(cancellationToken).ConfigureAwait(false);
                var before = await _session.ActAsync(() => actions.ReadAsync(cancellationToken)).ConfigureAwait(false);
                var request = await build(actions, before.Status).ConfigureAwait(false);
                try
                {
                    var after = await _session.ActAsync(() => actions.ExecuteAsync(request, cancellationToken)).ConfigureAwait(false);
                    if (after.RejectionReason is not null)
                        return Result(0, 1, after.RejectionReason, before, after, ItemSource.Other);
                    if (after.UnclearReason is not null)
                    {
                        if (request is CoreSpiel.EquipInventoryItem or CoreSpiel.UnequipInventoryItem or CoreSpiel.EquipCharacterFamiliar
                            && await DetectOpenEncounterReasonAsync(cancellationToken).ConfigureAwait(false) is { } openReason)
                            return Result(0, 1, openReason, before, after, ItemSource.Other);
                        return Unclear(after.UnclearReason, 0, before, after);
                    }
                    if (!after.ExplicitConfirmation && VerifyUnchangedWithoutConfirmation(request, before.Status, after.Status) is { } unchanged)
                        return Unclear(unchanged, 0, before, after);
                    return Result(1, 1, null, before, after, ItemSource.Other);
                }
                catch (CoreSpiel.CharacterActionOutcomeUnknownException unknown)
                {
                    return Unclear(unknown.Message, 0, before);
                }
            }, Succeeded, cancellationToken);
        }

        private async Task<string?> DetectOpenEncounterReasonAsync(CancellationToken cancellationToken)
        {
            try
            {
                var detection = await new CoreSpiel.OpenChoiceClient(_session.Http, _session.Client.Options.BaseUri)
                    .DetectAsync(cancellationToken).ConfigureAwait(false);
                return detection.Kind switch
                {
                    CoreSpiel.OpenChoiceKind.Choice => detection.Choice?.ChoiceId is { Length: > 0 } cid
                        ? $"A choice adventure is open ({cid}); finish it first."
                        : "A choice adventure is open; finish it first.",
                    CoreSpiel.OpenChoiceKind.Fight => "A fight is open; finish it first.",
                    _ => null
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || ex is TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private async Task<CoreSpiel.CharacterActionClient> OpenAsync(CancellationToken cancellationToken)
        {
            var hash = await _session.GetPasswordHashAsync(cancellationToken).ConfigureAwait(false);
            return new CoreSpiel.CharacterActionClient(_session.Http, hash, _session.Client.Policy);
        }

        private GuardedAction Guarded(GuardedActionKind kind, string summary, ItemRef? item, int quantity)
            => new(_session.Account.Id, kind, summary) { Item = item, Quantity = quantity };

        private string? OrganRefusal(CoreSpiel.KoLStatusSnapshot raw, ItemRef item, ConsumeKind kind, int quantity)
        {
            var status = ToStatus(raw);
            var organ = kind switch { ConsumeKind.Eat => status.Fullness, ConsumeKind.Drink => status.Inebriety, _ => status.Spleen };
            var size = _session.Client.Data.Item(item)?.OrganSize ?? 0;
            if (organ.Limit is not { } limit || size <= 0) return null;
            var needed = size * quantity;
            if (organ.Current + needed <= limit) return null;
            var name = kind switch { ConsumeKind.Eat => "fullness", ConsumeKind.Drink => "inebriety", _ => "spleen" };
            return $"Not enough room: {name} {organ.Current}/{limit}, {quantity} x item {item.Id} needs {needed}. Nothing was sent.";
        }

        private static CoreSpiel.CharacterConsumableKind CoreKind(ConsumeKind kind) => kind switch
        {
            ConsumeKind.Eat => CoreSpiel.CharacterConsumableKind.Food,
            ConsumeKind.Drink => CoreSpiel.CharacterConsumableKind.Drink,
            ConsumeKind.Chew => CoreSpiel.CharacterConsumableKind.Spleen,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        private static int Count(CoreSpiel.KoLInventorySnapshot inventory, int id)
        {
            var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return inventory.Items.Where(x => x.ItemId == key).Sum(x => x.Quantity);
        }

        private Status ToStatus(CoreSpiel.KoLStatusSnapshot snapshot) => Mapping.ToStatus(snapshot, _session.Client.Data);

        private ActionResult Result(int completed, int requested, string? rejection,
            CoreSpiel.CharacterActionSnapshot before, CoreSpiel.CharacterActionSnapshot after, ItemSource source)
        {
            var status = completed >= requested && rejection is null ? ActionStatus.Done
                : completed > 0 ? ActionStatus.Partial
                : ActionStatus.Rejected;
            var beforeInventory = Mapping.ToInventory(before.Inventory);
            var afterInventory = after.Inventory.IsStale ? beforeInventory : Mapping.ToInventory(after.Inventory);
            var gained = Mapping.Gained(beforeInventory, afterInventory);
            var result = new ActionResult(status, completed, status == ActionStatus.Done ? null : rejection ?? "KoL did not confirm it.", null)
            {
                ItemsGained = gained,
                ItemsLost = Mapping.Lost(beforeInventory, afterInventory),
                Before = ToStatus(before.Status),
                After = after.Status.IsStale ? null : ToStatus(after.Status)
            };
            if (result.After is { } fresh) _session.RaiseStatus(result.Before, fresh);
            if (gained.Count > 0) _session.RaiseItems(gained, source);
            return result;
        }

        private ActionResult Unclear(string message, int completed, CoreSpiel.CharacterActionSnapshot before, CoreSpiel.CharacterActionSnapshot? after = null)
        {
            var result = new ActionResult(ActionStatus.Unclear, completed, message, null)
            {
                Before = ToStatus(before.Status),
                After = after is { Status.IsStale: false } ? ToStatus(after.Status) : null
            };
            if (result.After is { } fresh) _session.RaiseStatus(result.Before, fresh);
            return result;
        }

        private static string? VerifyUnchangedWithoutConfirmation(
            CoreSpiel.CharacterAction request,
            CoreSpiel.KoLStatusSnapshot before,
            CoreSpiel.KoLStatusSnapshot after)
        {
            static int? ReadSlot(CoreSpiel.KoLStatusSnapshot s, string key, bool familiar = false)
            {
                if (s.Equipment.TryGetValue(key, out var raw) || (familiar && s.Equipment.TryGetValue("familiar", out raw)))
                    return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;
                return (s.EquipmentKnown || s.Equipment.Count > 0) ? 0 : null;
            }

            return request switch
            {
                CoreSpiel.EquipInventoryItem equip => ReadSlot(before, CoreSpiel.CharacterActionClient.SlotName(equip.Slot)) == equip.ItemId
                    ? $"KoL did not confirm equipping item #{equip.ItemId} in {equip.Slot} (slot did not change)."
                    : null,
                CoreSpiel.UnequipInventoryItem unequip => ReadSlot(before, CoreSpiel.CharacterActionClient.SlotName(unequip.Slot)) is null or 0
                    ? $"KoL did not confirm unequipping {unequip.Slot} (slot was not observed to change)."
                    : null,
                CoreSpiel.EquipCharacterFamiliar fam => ReadSlot(before, "familiarequip", familiar: true) == (fam.ItemId ?? 0)
                    ? $"KoL did not confirm updating familiar #{fam.FamiliarId} equipment (slot did not change)."
                    : null,
                _ => null
            };
        }

        private static bool Succeeded(ActionResult result) => result.Status is ActionStatus.Done or ActionStatus.Partial or ActionStatus.Unclear;
    }

    public enum ActionStatus { Done, Partial, Rejected, Unclear }

    /// <summary>Ein eigenes Familiar aus dem Terrarium (<c>familiar.php</c>).</summary>
    public sealed record OwnedFamiliar(
        int FamiliarId,
        string Species,
        string CustomName,
        int Weight,
        int? EquippedItemId,
        string? EquippedItemName,
        bool IsActive);

    /// <summary>Ein verfügbares Standard- (&gt; 0) oder Custom-Outfit (&lt; 0) aus <c>inventory.php?which=2</c>.</summary>
    public sealed record AvailableOutfit(
        int OutfitId,
        string Name,
        bool IsCustom);

    /// <summary>Ergebnis einer verändernden Aktion, mit Status vorher/nachher, wo gelesen.</summary>
    public sealed record ActionResult(ActionStatus Status, int Completed, string? Rejection, Page? Page)
    {
        public IReadOnlyList<InventoryItem> ItemsGained { get; init; } = Array.Empty<InventoryItem>();
        public IReadOnlyList<InventoryItem> ItemsLost { get; init; } = Array.Empty<InventoryItem>();
        public Status? Before { get; init; }
        public Status? After { get; init; }
    }
}
