using System.Globalization;
using KoLibri;
using KoLibri.Safety;

internal static partial class KolibriCli
{
    private const int KMailMaxAttachmentsPerMessage = 11;

    internal sealed record ParsedItemRequest(string Target, int? Quantity, bool SendAll);

    private sealed record ResolvedItemRequest(ItemRef Item, string Name, int Quantity, int OwnedBefore);

    private sealed record PlannedMailBatch(int BatchNumber, string Text, long Meat, IReadOnlyList<InventoryItem> Items);

    private sealed record ExecutedMailBatch(
        int BatchNumber,
        string Status,
        string? Message,
        long Meat,
        int DistinctItems,
        int TotalQuantity,
        IReadOnlyList<object> Items);

    internal static async Task<int> MailCommandAsync(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintMailHelp(Console.Out);
            return 0;
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        return sub switch
        {
            "inbox" => await MailListAsync(rest, MailFolder.Inbox, allowFolderOption: false),
            "saved" => await MailListAsync(rest, MailFolder.Saved, allowFolderOption: false),
            "outbox" => await MailListAsync(rest, MailFolder.Outbox, allowFolderOption: false),
            "list" => await MailListAsync(rest, MailFolder.Inbox, allowFolderOption: true),
            "send" => await MailSendAsync(rest),
            "save" => await MailSaveAsync(rest),
            "delete" => await MailDeleteAsync(rest),
            _ => Fail($"Unknown mail command: {args[0]}")
        };
    }

    internal static async Task<int> TransferCommandAsync(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintTransferHelp(Console.Out);
            return 0;
        }

        StrictOptions.Only(
            args,
            ["--from", "--role", "--to", "--meat", "--reserve", "--item", "--text", "--approval-token"],
            ["--all-tiny-plastics", "--execute"]);

        var fromText = StrictOptions.Value(args, "--from");
        var roleText = StrictOptions.Value(args, "--role");
        if (fromText is not null && roleText is not null)
            throw new ArgumentException("Use either --from or --role, not both.");

        var senderRoleText = fromText ?? roleText
            ?? throw new ArgumentException("--from main|mallbot (or --role) is required.");
        var recipientRoleText = StrictOptions.Value(args, "--to")
            ?? throw new ArgumentException("--to main|mallbot is required.");

        var fromRole = ParseRole(senderRoleText);
        var toRole = ParseRole(recipientRoleText);
        if (fromRole == toRole)
            throw new ArgumentException("--from and --to must be different roles.");

        var meat = StrictOptions.Long(args, "--meat", fallback: 0L, min: 0L, max: long.MaxValue);
        var reserve = StrictOptions.Long(args, "--reserve", fallback: 0L, min: 0L, max: long.MaxValue);
        var text = StrictOptions.Value(args, "--text") ?? string.Empty;
        var allTinyPlastics = HasFlag(args, "--all-tiny-plastics");
        var itemSpecs = StrictOptionValues(args, "--item").Select(ParseItemRequestSpec).ToArray();
        var execute = HasFlag(args, "--execute");
        var approvalToken = StrictOptions.Value(args, "--approval-token");

        if (itemSpecs.Length == 0 && !allTinyPlastics && meat == 0)
            throw new ArgumentException("Specify at least one --item, --all-tiny-plastics, or --meat N.");

        if (execute && !await AgentGuard.ApprovalTokenValidAsync(approvalToken).ConfigureAwait(false))
        {
            Console.Error.WriteLine("Missing or invalid --approval-token (run 'kolibri token show' or 'kolibri token mint'). Nothing was sent.");
            return 2;
        }

        var stateDir = ConfiguredStateDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoLibri");
        using var auditJournal = execute ? new AuditJournal(Path.Combine(stateDir, "audit.jsonl")) : null;

        var (fromClient, fromSession) = execute
            ? await OpenAsync(fromRole, auditJournal).ConfigureAwait(false)
            : await OpenReadOnlyNoReconnectAsync(fromRole).ConfigureAwait(false);
        await using var _fromClient = fromClient;
        await using var _fromSession = fromSession;
        auditJournal?.Attach(fromSession.Events);

        var (toClient, toSession) = execute
            ? await OpenAsync(toRole).ConfigureAwait(false)
            : await OpenReadOnlyNoReconnectAsync(toRole).ConfigureAwait(false);
        await using var _toClient = toClient;
        await using var _toSession = toSession;

        var fromStatus = await fromSession.Character.GetStatusAsync(refresh: true).ConfigureAwait(false);
        var toStatus = await toSession.Character.GetStatusAsync(refresh: true).ConfigureAwait(false);

        var fromPlayerName = fromStatus.PlayerName?.Trim() ?? string.Empty;
        var toPlayerName = toStatus.PlayerName?.Trim() ?? string.Empty;
        var fromPlayerId = fromStatus.PlayerId ?? fromSession.Account.PlayerId;
        var toPlayerId = toStatus.PlayerId ?? toSession.Account.PlayerId;

        if (string.IsNullOrWhiteSpace(toPlayerName))
        {
            WriteBlockedTransfer(fromRole, fromPlayerName, fromPlayerId, toRole, toPlayerName, toPlayerId,
                "RecipientUnknown", $"Could not determine the live KoL player name for '{toRole}'. Nothing was sent.");
            return 3;
        }

        if ((fromPlayerId is not null && toPlayerId is not null && fromPlayerId.Value == toPlayerId.Value)
            || (!string.IsNullOrWhiteSpace(fromPlayerName) && string.Equals(fromPlayerName, toPlayerName, StringComparison.OrdinalIgnoreCase)))
        {
            WriteBlockedTransfer(fromRole, fromPlayerName, fromPlayerId, toRole, toPlayerName, toPlayerId,
                "SameAccount", $"'{fromRole}' and '{toRole}' resolved to the same KoL account ('{toPlayerName}'). Nothing was sent.");
            return 3;
        }

        return await ExecuteOrPreviewSendAsync(
            kind: "transfer",
            fromRole: fromRole,
            data: fromClient.Data,
            fromSession: fromSession,
            fromStatus: fromStatus,
            recipient: toPlayerName,
            toRole: toRole,
            toPlayerId: toPlayerId,
            itemSpecs: itemSpecs,
            allTinyPlastics: allTinyPlastics,
            meat: meat,
            reserve: reserve,
            text: text,
            execute: execute).ConfigureAwait(false);
    }

    private static async Task<int> MailListAsync(string[] args, MailFolder defaultFolder, bool allowFolderOption)
    {
        var valueOptions = allowFolderOption
            ? new[] { "--role", "--page", "--folder" }
            : new[] { "--role", "--page" };
        StrictOptions.Only(args, valueOptions, Array.Empty<string>());
        var role = StrictOptions.Role(args);
        var page = StrictOptions.Int(args, "--page", fallback: 1, min: 1, max: 100_000);
        var folder = allowFolderOption && StrictOptions.Value(args, "--folder") is { } folderText
            ? ParseMailFolder(folderText)
            : defaultFolder;

        var (client, session) = await OpenAsync(role).ConfigureAwait(false);
        await using var _ = client;
        await using var __ = session;

        var mailPage = await session.Mail.GetAsync(folder, page).ConfigureAwait(false);
        WriteJson(new
        {
            role = role.ToString(),
            folder = mailPage.Folder.ToString(),
            page = mailPage.Page,
            pageCount = mailPage.PageCount,
            hasNextPage = mailPage.PageCount > mailPage.Page,
            count = mailPage.Entries.Count,
            entries = mailPage.Entries.Select(e => new
            {
                id = e.Id,
                from = e.From,
                at = e.At,
                text = e.Text,
                meat = e.Meat,
                items = e.Items.Select(i => new
                {
                    itemId = i.Item.Id.ToString(CultureInfo.InvariantCulture),
                    name = i.Name,
                    quantity = i.Quantity
                }).ToArray()
            }).ToArray()
        });
        return 0;
    }

    private static async Task<int> MailSendAsync(string[] args)
    {
        StrictOptions.Only(
            args,
            ["--role", "--to", "--text", "--meat", "--reserve", "--item", "--approval-token"],
            ["--execute"]);

        var role = StrictOptions.Role(args);
        var recipient = StrictOptions.Value(args, "--to")?.Trim()
            ?? throw new ArgumentException("--to PLAYER_OR_ID is required.");
        var text = StrictOptions.Value(args, "--text") ?? string.Empty;
        var meat = StrictOptions.Long(args, "--meat", fallback: 0L, min: 0L, max: long.MaxValue);
        var reserve = StrictOptions.Long(args, "--reserve", fallback: 0L, min: 0L, max: long.MaxValue);
        var itemSpecs = StrictOptionValues(args, "--item").Select(ParseItemRequestSpec).ToArray();
        var execute = HasFlag(args, "--execute");
        var approvalToken = StrictOptions.Value(args, "--approval-token");

        if (itemSpecs.Length == 0 && meat == 0 && string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("A KMail must include --text, --meat N, or at least one --item.");

        if (execute && !await AgentGuard.ApprovalTokenValidAsync(approvalToken).ConfigureAwait(false))
        {
            Console.Error.WriteLine("Missing or invalid --approval-token (run 'kolibri token show' or 'kolibri token mint'). Nothing was sent.");
            return 2;
        }

        var stateDir = ConfiguredStateDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoLibri");
        using var auditJournal = execute ? new AuditJournal(Path.Combine(stateDir, "audit.jsonl")) : null;

        var (client, session) = execute
            ? await OpenAsync(role, auditJournal).ConfigureAwait(false)
            : await OpenReadOnlyNoReconnectAsync(role).ConfigureAwait(false);
        await using var _ = client;
        await using var __ = session;
        auditJournal?.Attach(session.Events);

        var status = await session.Character.GetStatusAsync(refresh: true).ConfigureAwait(false);

        return await ExecuteOrPreviewSendAsync(
            kind: "mail",
            fromRole: role,
            data: client.Data,
            fromSession: session,
            fromStatus: status,
            recipient: recipient,
            toRole: null,
            toPlayerId: null,
            itemSpecs: itemSpecs,
            allTinyPlastics: false,
            meat: meat,
            reserve: reserve,
            text: text,
            execute: execute).ConfigureAwait(false);
    }

    private static async Task<int> MailSaveAsync(string[] args)
    {
        StrictOptions.Only(args, ["--role", "--id", "--approval-token"], ["--execute"]);
        var role = StrictOptions.Role(args);
        var messageId = ParseMailMessageId(StrictOptions.Value(args, "--id"));
        var execute = HasFlag(args, "--execute");
        var approvalToken = StrictOptions.Value(args, "--approval-token");

        if (execute && !await AgentGuard.ApprovalTokenValidAsync(approvalToken).ConfigureAwait(false))
        {
            Console.Error.WriteLine("Missing or invalid --approval-token (run 'kolibri token show' or 'kolibri token mint'). Nothing was sent.");
            return 2;
        }

        if (!execute)
        {
            WriteJson(new
            {
                executed = false,
                action = "save",
                role = role.ToString(),
                folder = MailFolder.Inbox.ToString(),
                messageId
            });
            return 0;
        }

        var stateDir = ConfiguredStateDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoLibri");
        using var auditJournal = new AuditJournal(Path.Combine(stateDir, "audit.jsonl"));

        var (client, session) = await OpenAsync(role, auditJournal).ConfigureAwait(false);
        await using var _ = client;
        await using var __ = session;
        auditJournal.Attach(session.Events);

        await session.Character.GetStatusAsync(refresh: true).ConfigureAwait(false);
        try
        {
            await session.Mail.SaveAsync(messageId).ConfigureAwait(false);
        }
        catch (ActionDeniedException denied)
        {
            WriteJson(new
            {
                executed = true,
                saved = false,
                blocked = true,
                reason = "ActionDenied",
                message = denied.Message,
                action = "save",
                role = role.ToString(),
                folder = MailFolder.Inbox.ToString(),
                messageId
            });
            return 3;
        }

        WriteJson(new
        {
            executed = true,
            saved = true,
            action = "save",
            role = role.ToString(),
            folder = MailFolder.Inbox.ToString(),
            messageId
        });
        return 0;
    }

    private static async Task<int> MailDeleteAsync(string[] args)
    {
        StrictOptions.Only(args, ["--role", "--id", "--folder", "--approval-token"], ["--execute"]);
        var role = StrictOptions.Role(args);
        var messageId = ParseMailMessageId(StrictOptions.Value(args, "--id"));
        var folder = StrictOptions.Value(args, "--folder") is { } folderText
            ? ParseMailFolder(folderText)
            : MailFolder.Inbox;
        var execute = HasFlag(args, "--execute");
        var approvalToken = StrictOptions.Value(args, "--approval-token");

        if (execute && !await AgentGuard.ApprovalTokenValidAsync(approvalToken).ConfigureAwait(false))
        {
            Console.Error.WriteLine("Missing or invalid --approval-token (run 'kolibri token show' or 'kolibri token mint'). Nothing was sent.");
            return 2;
        }

        if (!execute)
        {
            WriteJson(new
            {
                executed = false,
                action = "delete",
                role = role.ToString(),
                folder = folder.ToString(),
                messageId
            });
            return 0;
        }

        var stateDir = ConfiguredStateDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoLibri");
        using var auditJournal = new AuditJournal(Path.Combine(stateDir, "audit.jsonl"));

        var (client, session) = await OpenAsync(role, auditJournal).ConfigureAwait(false);
        await using var _ = client;
        await using var __ = session;
        auditJournal.Attach(session.Events);

        await session.Character.GetStatusAsync(refresh: true).ConfigureAwait(false);
        try
        {
            await session.Mail.DeleteAsync(folder, messageId).ConfigureAwait(false);
        }
        catch (ActionDeniedException denied)
        {
            WriteJson(new
            {
                executed = true,
                deleted = false,
                blocked = true,
                reason = "ActionDenied",
                message = denied.Message,
                action = "delete",
                role = role.ToString(),
                folder = folder.ToString(),
                messageId
            });
            return 3;
        }

        WriteJson(new
        {
            executed = true,
            deleted = true,
            action = "delete",
            role = role.ToString(),
            folder = folder.ToString(),
            messageId
        });
        return 0;
    }

    private static async Task<int> ExecuteOrPreviewSendAsync(
        string kind,
        AccountRole fromRole,
        GameData data,
        KolibriSession fromSession,
        Status fromStatus,
        string recipient,
        AccountRole? toRole,
        int? toPlayerId,
        IReadOnlyList<ParsedItemRequest> itemSpecs,
        bool allTinyPlastics,
        long meat,
        long reserve,
        string text,
        bool execute)
    {
        Inventory? inventory = null;
        if (itemSpecs.Count > 0 || allTinyPlastics)
            inventory = await fromSession.Inventory.GetAsync(refresh: true).ConfigureAwait(false);

        var skippedUntradeable = new List<object>();
        var mergedByItemId = new Dictionary<int, (ItemInfo Info, int RequestedQty, bool SendAll)>();

        if (allTinyPlastics && inventory is not null)
        {
            foreach (var inv in inventory.Items.Where(i => i.Quantity > 0).OrderBy(i => i.Item.Id))
            {
                var info = data.Item(inv.Item);
                var displayName = info?.Name ?? inv.Name;
                if (!displayName.StartsWith("tiny plastic ", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (info is null || !info.Tradeable)
                {
                    skippedUntradeable.Add(new
                    {
                        itemId = inv.Item.Id.ToString(CultureInfo.InvariantCulture),
                        name = displayName,
                        quantity = inv.Quantity,
                        reason = info is null ? "UnknownTradeability" : "UntradeableItem"
                    });
                    continue;
                }

                mergedByItemId[info.Item.Id] = (info, 0, true);
            }
        }

        foreach (var spec in itemSpecs)
        {
            var resolved = ResolveRequestedItem(spec.Target, data, inventory!);
            if (resolved.Info is null)
            {
                return WriteBlockedSend(kind, fromRole, fromStatus, recipient, toRole, toPlayerId, meat, reserve,
                    "UnknownTradeability",
                    $"Item #{resolved.Item.Id} ({resolved.DisplayName}) is not in KoLmafia data; tradeability cannot be verified. Nothing was sent.",
                    skippedUntradeable);
            }
            if (!resolved.Info.Tradeable)
            {
                return WriteBlockedSend(kind, fromRole, fromStatus, recipient, toRole, toPlayerId, meat, reserve,
                    "UntradeableItem",
                    $"Item #{resolved.Info.Item.Id} ({resolved.Info.Name}) is not tradeable and cannot be sent via KMail. Nothing was sent.",
                    skippedUntradeable);
            }

            if (mergedByItemId.TryGetValue(resolved.Info.Item.Id, out var existing))
            {
                var sendAll = existing.SendAll || spec.SendAll;
                var sumQty = sendAll ? 0 : checked(existing.RequestedQty + spec.Quantity!.Value);
                mergedByItemId[resolved.Info.Item.Id] = (resolved.Info, sumQty, sendAll);
            }
            else
            {
                mergedByItemId[resolved.Info.Item.Id] = (resolved.Info, spec.SendAll ? 0 : spec.Quantity!.Value, spec.SendAll);
            }
        }

        var resolvedItems = new List<ResolvedItemRequest>(mergedByItemId.Count);
        foreach (var (_, entry) in mergedByItemId.OrderBy(kv => kv.Key))
        {
            var owned = inventory!.Count(entry.Info.Item);
            var qty = entry.SendAll ? owned : entry.RequestedQty;
            if (qty <= 0 || owned < qty)
            {
                return WriteBlockedSend(kind, fromRole, fromStatus, recipient, toRole, toPlayerId, meat, reserve,
                    "InsufficientInventory",
                    $"Insufficient inventory for #{entry.Info.Item.Id} ({entry.Info.Name}): requested {(entry.SendAll ? "all (>= 1)" : qty.ToString(CultureInfo.InvariantCulture))}, owned {owned}. Nothing was sent.",
                    skippedUntradeable);
            }
            resolvedItems.Add(new ResolvedItemRequest(entry.Info.Item, entry.Info.Name, qty, owned));
        }

        if (kind == "transfer" && resolvedItems.Count == 0 && meat == 0)
        {
            return WriteBlockedSend(kind, fromRole, fromStatus, recipient, toRole, toPlayerId, meat, reserve,
                "NothingToTransfer",
                "No tradeable items matched and --meat is 0. Nothing was sent.",
                skippedUntradeable);
        }

        if (meat > fromStatus.Meat)
        {
            return WriteBlockedSend(kind, fromRole, fromStatus, recipient, toRole, toPlayerId, meat, reserve,
                "InsufficientMeat",
                $"Insufficient Meat: requested {meat:N0}, available {fromStatus.Meat:N0}. Nothing was sent.",
                skippedUntradeable);
        }

        if (fromStatus.Meat - meat < reserve)
        {
            return WriteBlockedSend(kind, fromRole, fromStatus, recipient, toRole, toPlayerId, meat, reserve,
                "ReserveBreached",
                $"Reserve check failed: {fromStatus.Meat:N0} - {meat:N0} = {fromStatus.Meat - meat:N0} Meat < reserve {reserve:N0}. Nothing was sent.",
                skippedUntradeable);
        }

        var batches = BuildMailBatches(resolvedItems, meat, text);
        var totalDistinctItems = resolvedItems.Count;
        var totalItemQuantity = resolvedItems.Sum(i => i.Quantity);

        if (!execute)
        {
            WriteJson(new
            {
                kind,
                executed = false,
                ready = true,
                fromRole = fromRole.ToString(),
                fromPlayerName = fromStatus.PlayerName,
                fromPlayerId = (fromStatus.PlayerId ?? fromSession.Account.PlayerId)?.ToString(CultureInfo.InvariantCulture),
                toRole = toRole?.ToString(),
                to = recipient,
                toPlayerId = toPlayerId?.ToString(CultureInfo.InvariantCulture),
                senderMeatBefore = fromStatus.Meat,
                meat,
                reserve,
                senderMeatAfter = fromStatus.Meat - meat,
                totalDistinctItems,
                totalItemQuantity,
                batchCount = batches.Count,
                batches = batches.Select(b => new
                {
                    batchNumber = b.BatchNumber,
                    meat = b.Meat,
                    text = b.Text,
                    distinctItems = b.Items.Count,
                    totalQuantity = b.Items.Sum(i => i.Quantity),
                    items = b.Items.Select(ItemDocument).ToArray()
                }).ToArray(),
                skippedUntradeable
            });
            return 0;
        }

        var executedBatches = new List<ExecutedMailBatch>(batches.Count);
        var batchesSent = 0;
        var refused = false;
        var unclear = false;

        foreach (var batch in batches)
        {
            MailSendResult result;
            try
            {
                result = await fromSession.Mail.SendAsync(new MailMessage(recipient, batch.Text)
                {
                    Items = batch.Items,
                    Meat = batch.Meat
                }).ConfigureAwait(false);
            }
            catch (ActionDeniedException denied)
            {
                executedBatches.Add(new ExecutedMailBatch(
                    batch.BatchNumber,
                    MailSendStatus.Refused.ToString(),
                    denied.Message,
                    batch.Meat,
                    batch.Items.Count,
                    batch.Items.Sum(i => i.Quantity),
                    batch.Items.Select(ItemDocument).ToArray()));
                refused = true;
                break;
            }
            catch (OperationCanceledException ex) when (string.Equals(ex.GetType().Name, "KoLMailCanceledAfterSendException", StringComparison.Ordinal))
            {
                executedBatches.Add(new ExecutedMailBatch(
                    batch.BatchNumber,
                    MailSendStatus.Unclear.ToString(),
                    ex.Message,
                    batch.Meat,
                    batch.Items.Count,
                    batch.Items.Sum(i => i.Quantity),
                    batch.Items.Select(ItemDocument).ToArray()));
                unclear = true;
                break;
            }

            executedBatches.Add(new ExecutedMailBatch(
                batch.BatchNumber,
                result.Status.ToString(),
                result.Message,
                batch.Meat,
                batch.Items.Count,
                batch.Items.Sum(i => i.Quantity),
                batch.Items.Select(ItemDocument).ToArray()));

            if (result.Status == MailSendStatus.Sent)
            {
                batchesSent++;
                continue;
            }

            if (result.Status == MailSendStatus.Unclear)
            {
                unclear = true;
                break;
            }

            refused = true;
            break;
        }

        WriteJson(new
        {
            kind,
            executed = true,
            sent = !refused && !unclear && batchesSent == batches.Count,
            refused,
            unclear,
            fromRole = fromRole.ToString(),
            fromPlayerName = fromStatus.PlayerName,
            fromPlayerId = (fromStatus.PlayerId ?? fromSession.Account.PlayerId)?.ToString(CultureInfo.InvariantCulture),
            toRole = toRole?.ToString(),
            to = recipient,
            toPlayerId = toPlayerId?.ToString(CultureInfo.InvariantCulture),
            senderMeatBefore = fromStatus.Meat,
            meat,
            reserve,
            totalDistinctItems,
            totalItemQuantity,
            batchCount = batches.Count,
            batchesAttempted = executedBatches.Count,
            batchesSent,
            batches = executedBatches,
            skippedUntradeable
        });

        if (unclear) return 4;
        if (refused) return 3;
        return 0;
    }

    private static IReadOnlyList<PlannedMailBatch> BuildMailBatches(
        IReadOnlyList<ResolvedItemRequest> items,
        long meat,
        string text)
    {
        if (items.Count == 0)
            return [new PlannedMailBatch(1, text, meat, Array.Empty<InventoryItem>())];

        var chunks = items.Chunk(KMailMaxAttachmentsPerMessage).ToArray();
        var total = chunks.Length;
        var batches = new List<PlannedMailBatch>(total);
        for (var i = 0; i < total; i++)
        {
            var batchNumber = i + 1;
            var batchMeat = i == 0 ? meat : 0L;
            var batchText = total == 1 || string.IsNullOrWhiteSpace(text)
                ? text
                : FormattableString.Invariant($"{text} ({batchNumber}/{total})");
            var batchItems = chunks[i]
                .Select(x => new InventoryItem(x.Item, x.Name, x.Quantity))
                .ToArray();
            batches.Add(new PlannedMailBatch(batchNumber, batchText, batchMeat, batchItems));
        }
        return batches;
    }

    private static (ItemRef Item, ItemInfo? Info, string DisplayName) ResolveRequestedItem(
        string target,
        GameData data,
        Inventory inventory)
    {
        var trimmed = target.Trim();
        if (trimmed.StartsWith('#') && trimmed.Length > 1)
        {
            var rawId = trimmed[1..];
            if (!rawId.All(char.IsAsciiDigit) || !int.TryParse(rawId, NumberStyles.None, CultureInfo.InvariantCulture, out var hashId) || hashId <= 0)
                throw new ArgumentException($"Invalid item id '{target}'.");
            var info = data.Item(new ItemRef(hashId));
            var invName = inventory.Items.FirstOrDefault(i => i.Item.Id == hashId)?.Name;
            return (new ItemRef(hashId), info, info?.Name ?? invName ?? $"Item #{hashId}");
        }

        if (trimmed.All(char.IsAsciiDigit))
        {
            if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw new ArgumentException($"Invalid item id '{target}'.");
            var info = data.Item(new ItemRef(id));
            var invName = inventory.Items.FirstOrDefault(i => i.Item.Id == id)?.Name;
            return (new ItemRef(id), info, info?.Name ?? invName ?? $"Item #{id}");
        }

        var invMatches = inventory.Items
            .Select(i => (Inv: i, Info: data.Item(i.Item)))
            .Where(x => string.Equals(x.Inv.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                || (x.Info is not null && string.Equals(x.Info.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(x => x.Inv.Item.Id)
            .ToArray();
        if (invMatches.Length == 1)
        {
            var match = invMatches[0];
            return (match.Inv.Item, match.Info, match.Info?.Name ?? match.Inv.Name);
        }
        if (invMatches.Length > 1)
        {
            var candidates = string.Join(", ", invMatches.Select(m => $"#{m.Inv.Item.Id} ({m.Info?.Name ?? m.Inv.Name})"));
            throw new ArgumentException($"Ambiguous item name '{trimmed}' matches multiple items in inventory: {candidates}. Specify the numeric item ID instead.");
        }

        if (data.FindItem(trimmed) is { } catalogMatch)
            return (catalogMatch.Item, catalogMatch, catalogMatch.Name);

        throw new ArgumentException($"Item '{trimmed}' was not found in KoLmafia data or inventory.");
    }

    internal static ParsedItemRequest ParseItemRequestSpec(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("--item cannot be empty.");

        var spec = raw.Trim();
        var lastColon = spec.LastIndexOf(':');
        if (lastColon > 0 && lastColon < spec.Length - 1)
        {
            var suffix = spec[(lastColon + 1)..].Trim();
            if (suffix.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                var target = spec[..lastColon].Trim();
                if (target.Length == 0)
                    throw new ArgumentException($"Invalid --item '{raw}': missing item ID or name before ':all'.");
                return new ParsedItemRequest(target, null, SendAll: true);
            }

            if (LooksLikeQuantitySuffix(suffix))
            {
                var target = spec[..lastColon].Trim();
                if (target.Length == 0)
                    throw new ArgumentException($"Invalid --item '{raw}': missing item ID or name before ':{suffix}'.");
                var normalized = suffix.Replace("_", string.Empty, StringComparison.Ordinal);
                if (!int.TryParse(normalized, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var qty) || qty <= 0)
                    throw new ArgumentException($"Invalid quantity '{suffix}' in --item '{raw}'. Quantity must be a positive whole number or 'all'.");
                return new ParsedItemRequest(target, qty, SendAll: false);
            }
        }

        return new ParsedItemRequest(spec, 1, SendAll: false);
    }

    private static bool LooksLikeQuantitySuffix(string suffix)
    {
        if (suffix.Length == 0) return false;
        var start = suffix[0] is '+' or '-' ? 1 : 0;
        if (start >= suffix.Length) return false;
        var hasDigit = false;
        for (var i = start; i < suffix.Length; i++)
        {
            if (char.IsAsciiDigit(suffix[i]))
            {
                hasDigit = true;
                continue;
            }
            if (suffix[i] == '_') continue;
            return false;
        }
        return hasDigit;
    }

    private static MailFolder ParseMailFolder(string value) => value.Trim().ToLowerInvariant() switch
    {
        "inbox" => MailFolder.Inbox,
        "saved" => MailFolder.Saved,
        "outbox" => MailFolder.Outbox,
        var other => throw new ArgumentException($"--folder must be inbox, saved, or outbox, got '{other}'.")
    };

    private static string ParseMailMessageId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("--id MSG_ID is required.");
        var trimmed = raw.Trim();
        if (!trimmed.All(char.IsAsciiDigit) || !long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            throw new ArgumentException($"--id must be a positive numeric KMail message ID, got '{raw}'.");
        return trimmed;
    }

    private static IReadOnlyList<string> StrictOptionValues(string[] args, string name)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1]))
                throw new ArgumentException($"{name} requires a value.");
            values.Add(args[++i]);
        }
        return values;
    }

    private static object ItemDocument(InventoryItem item) => new
    {
        itemId = item.Item.Id.ToString(CultureInfo.InvariantCulture),
        name = item.Name,
        quantity = item.Quantity
    };

    private static int WriteBlockedSend(
        string kind,
        AccountRole fromRole,
        Status fromStatus,
        string recipient,
        AccountRole? toRole,
        int? toPlayerId,
        long meat,
        long reserve,
        string reason,
        string message,
        IReadOnlyList<object> skippedUntradeable)
    {
        WriteJson(new
        {
            kind,
            executed = false,
            ready = false,
            blocked = true,
            reason,
            message,
            fromRole = fromRole.ToString(),
            fromPlayerName = fromStatus.PlayerName,
            toRole = toRole?.ToString(),
            to = recipient,
            toPlayerId = toPlayerId?.ToString(CultureInfo.InvariantCulture),
            senderMeatBefore = fromStatus.Meat,
            meat,
            reserve,
            skippedUntradeable
        });
        return 3;
    }

    private static void WriteBlockedTransfer(
        AccountRole fromRole,
        string fromPlayerName,
        int? fromPlayerId,
        AccountRole toRole,
        string toPlayerName,
        int? toPlayerId,
        string reason,
        string message)
    {
        WriteJson(new
        {
            kind = "transfer",
            executed = false,
            ready = false,
            blocked = true,
            reason,
            message,
            fromRole = fromRole.ToString(),
            fromPlayerName,
            fromPlayerId = fromPlayerId?.ToString(CultureInfo.InvariantCulture),
            toRole = toRole.ToString(),
            to = toPlayerName,
            toPlayerId = toPlayerId?.ToString(CultureInfo.InvariantCulture)
        });
    }

    private static void PrintMailHelp(TextWriter w)
    {
        w.WriteLine("mail / kmail - read, send, save or delete KoL KMails (send/save/delete preview by default):");
        w.WriteLine("  mail inbox|saved|outbox [--role main|mallbot] [--page N]");
        w.WriteLine("  mail list [--folder inbox|saved|outbox] [--role main|mallbot] [--page N]");
        w.WriteLine("  mail send --to PLAYER_OR_ID [--role main|mallbot] [--text MSG] [--meat N] [--reserve N]");
        w.WriteLine("            [--item ID_OR_NAME[:QTY|all]]... [--execute --approval-token TOKEN]");
        w.WriteLine("  mail save --id MSG_ID [--role main|mallbot] [--execute --approval-token TOKEN]");
        w.WriteLine("  mail delete --id MSG_ID [--folder inbox|saved|outbox] [--role main|mallbot] [--execute --approval-token TOKEN]");
    }

    private static void PrintTransferHelp(TextWriter w)
    {
        w.WriteLine("transfer - send items and/or Meat between your own main and mallbot accounts (preview by default):");
        w.WriteLine("  transfer --from main|mallbot --to main|mallbot [--meat N] [--reserve N] [--text MSG]");
        w.WriteLine("           [--item ID_OR_NAME[:QTY|all]]... [--all-tiny-plastics] [--execute --approval-token TOKEN]");
    }
}
