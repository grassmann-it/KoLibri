using System.Globalization;
using KoLibri;
using KoLibri.Extras;
using KoLibri.Safety;

internal static partial class KolibriCli
{
    private static readonly string[] ArbitrageScanValueOptions =
    [
        "--role", "--watchlist", "--max-ratio", "--min-sales", "--max-units-per-item",
        "--item-budget-percent", "--day-budget-percent", "--reserve-percent",
        "--min-profit", "--tax", "--approval-token"
    ];

    private static readonly string[] ArbitrageScanFlags =
    [
        "--auto-buy", "--execute", "--refresh"
    ];

    /// <summary>Live Meat or an error: a cached value must never decide a purchase.</summary>
    private static async Task<long> FreshMeatAsync(KolibriSession session, CancellationToken ct)
        => (await session.Character.GetStatusAsync(refresh: true, ct).ConfigureAwait(false)).Meat;

    private static async Task<int> ArbitrageAsync(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0])) { PrintArbitrageHelp(); return args.Length == 0 ? 2 : 0; }
        return args[0].ToLowerInvariant() switch
        {
            "plan" => await ArbitragePlanOrBuyAsync(args[1..], buy: false),
            "buy" => await ArbitragePlanOrBuyAsync(args[1..], buy: true),
            "scan" => await ArbitrageScanAsync(args[1..]),
            _ => Fail($"Unknown arbitrage command: {args[0]}")
        };
    }

    private static void PrintArbitrageHelp() => PrintArbitrageHelp(Console.Out);

    private static void PrintArbitrageHelp(TextWriter w)
    {
        w.WriteLine("  arbitrage plan --role mallbot --item ITEM_ID [--max-price N] [--budget N] [--margin PERCENT]");
        w.WriteLine("                 [--tax PERCENT] [--reserve N] [--units N] [--reference-price N] [--refresh]   (read-only)");
        w.WriteLine("  arbitrage buy  ...same options... [--execute --approval-token TOKEN] [--then list --price N | --then send-to main]");
        w.WriteLine("                 without --execute: plan plus a preview of every purchase; nothing is sent");
        w.WriteLine("  arbitrage scan [--role mallbot] [--watchlist PATH] [--max-ratio 0.5] [--min-sales 8]");
        w.WriteLine("                 [--max-units-per-item N] [--item-budget-percent 5] [--day-budget-percent 15]");
        w.WriteLine("                 [--reserve-percent 50] [--min-profit 50000] [--tax 0] [--refresh]");
        w.WriteLine("                 [--auto-buy [--execute --approval-token TOKEN]]");
        w.WriteLine("                 default: read-only scan; --auto-buy without --execute: preview; --auto-buy --execute: buy");
    }

    private static double StrictDouble(string[] args, string name, double fallback)
    {
        var text = StrictOptions.Value(args, name);
        if (text is null) return fallback;
        var cleaned = text.Replace("_", "", StringComparison.Ordinal);
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new ArgumentException($"{name} must be a finite number, got '{text}'.");
        return value;
    }

    private static long StrictLongClean(string[] args, string name, long fallback, long min, long max)
    {
        var text = StrictOptions.Value(args, name);
        if (text is null) return fallback;
        var cleaned = text.Replace("_", "", StringComparison.Ordinal);
        if (!long.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException($"{name} must be a whole number, got '{text}'.");
        if (value < min || value > max)
            throw new ArgumentException($"{name} must be between {min} and {max}, got {value}.");
        return value;
    }

    private static int? StrictOptionalInt(string[] args, string name, int min, int max)
    {
        var text = StrictOptions.Value(args, name);
        if (text is null) return null;
        var cleaned = text.Replace("_", "", StringComparison.Ordinal);
        if (!int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException($"{name} must be a whole number, got '{text}'.");
        if (value < min || value > max)
            throw new ArgumentException($"{name} must be between {min} and {max}, got {value}.");
        return value;
    }

    private static async Task<int> ArbitrageScanAsync(string[] args)
    {
        if (args.Length > 0 && IsHelp(args[0]))
        {
            PrintArbitrageHelp();
            return 0;
        }

        StrictOptions.Only(args, ArbitrageScanValueOptions, ArbitrageScanFlags);

        var role = ParseRole(StrictOptions.Value(args, "--role") ?? "mallbot");
        var watchlistPath = StrictOptions.Value(args, "--watchlist");
        var scanOptions = new ArbitrageScanOptions
        {
            MaxRatio = StrictDouble(args, "--max-ratio", ArbitrageScanOptions.DefaultMaxRatio),
            MinSales = StrictOptions.Int(args, "--min-sales", ArbitrageScanOptions.DefaultMinSales, 1, int.MaxValue),
            MaxUnitsPerItem = StrictOptionalInt(args, "--max-units-per-item", 1, int.MaxValue),
            ItemBudgetPercent = StrictDouble(args, "--item-budget-percent", ArbitrageScanOptions.DefaultItemBudgetPercent),
            DayBudgetPercent = StrictDouble(args, "--day-budget-percent", ArbitrageScanOptions.DefaultDayBudgetPercent),
            ReservePercent = StrictDouble(args, "--reserve-percent", ArbitrageScanOptions.DefaultReservePercent),
            MinProfit = StrictLongClean(args, "--min-profit", ArbitrageScanOptions.DefaultMinProfit, 0, long.MaxValue),
            MallTaxPercent = StrictDouble(args, "--tax", ArbitrageScanOptions.DefaultMallTaxPercent)
        };
        scanOptions.Validate();

        var autoBuy = HasFlag(args, "--auto-buy");
        var execute = HasFlag(args, "--execute");
        var refresh = HasFlag(args, "--refresh");
        var token = StrictOptions.Value(args, "--approval-token");

        if (execute && !autoBuy)
            throw new ArgumentException("--execute requires --auto-buy on 'arbitrage scan'. Nothing was sent.");
        if (execute && !await AgentGuard.ApprovalTokenValidAsync(token).ConfigureAwait(false))
            throw new ArgumentException("The supplied approval token is missing or does not match the stored approval token. Nothing was sent.");

        var stateDir = ConfiguredStateDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoLibri");
        var (watchlistIds, _) = ArbitrageWatchlist.LoadOptional(watchlistPath, stateDir);

        FileStream? executeLock = null;
        if (execute)
        {
            var lockPath = Path.Combine(stateDir, $"arbitrage-scan-{role.ToString().ToLowerInvariant()}.lock");
            try
            {
                Directory.CreateDirectory(stateDir);
                executeLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                WriteJson(new
                {
                    command = "arbitrage scan",
                    readOnly = false,
                    autoBuy = true,
                    executed = false,
                    role = role.ToString(),
                    locked = true,
                    lockPath,
                    reason = "ScanLockHeld",
                    message = $"Another 'arbitrage scan --auto-buy --execute' run is already active for role '{role.ToString().ToLowerInvariant()}'. Nothing was sent.",
                    unitsBought = 0,
                    meatSpent = 0L,
                    unclear = false
                });
                return 3;
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new InvalidOperationException($"Could not acquire scan lock '{lockPath}': {ex.Message} Nothing was sent.", ex);
            }
        }
        using var _executeLock = executeLock;

        var auditPath = Path.Combine(stateDir, "audit.jsonl");
        using var auditJournal = execute ? new AuditJournal(auditPath) : null;

        var (client, session) = await OpenAsync(role, auditJournal).ConfigureAwait(false);
        await using var _ = client;
        await using var __ = session;
        auditJournal?.Attach(session.Events);

        var effectiveStateDir = client.Options.StateDirectory ?? stateDir;
        var effectiveAuditPath = Path.Combine(effectiveStateDir, "audit.jsonl");

        var ct = CancellationToken.None;
        var status = await session.Character.GetStatusAsync(refresh: true, ct).ConfigureAwait(false);
        var startMeat = status.Meat;

        var accounts = await client.Accounts.ListAsync(ct).ConfigureAwait(false);
        var ownStoreIds = new HashSet<int>(accounts.Where(a => a.PlayerId.HasValue).Select(a => a.PlayerId!.Value));
        if (session.Account.PlayerId is { } sessionPlayerId) ownStoreIds.Add(sessionPlayerId);
        if (status.PlayerId is { } livePlayerId) ownStoreIds.Add(livePlayerId);
        var ownStoreIdStrings = ownStoreIds.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        var ownStoreNames = new HashSet<string>(
            accounts.Select(a => a.PlayerName)
                .Append(session.Account.PlayerName)
                .Append(status.PlayerName)
                .Where(n => !string.IsNullOrWhiteSpace(n)),
            StringComparer.OrdinalIgnoreCase);

        var clock = ClockOverride ?? TimeProvider.System;
        var accountKey = role.ToString();
        var ledger = new ArbitrageSpendLedger(Path.Combine(effectiveStateDir, "arbitrage-ledger.json"), clock);
        var spentToday = ledger.CountedToday(accountKey);
        var dayMeatStore = new ArbitrageDayMeatStore(Path.Combine(effectiveStateDir, ArbitrageDayMeatStore.DefaultFileName), clock);
        var initialGameDay = dayMeatStore.CurrentGameDay;
        var dayStartMeat = dayMeatStore.GetOrRecord(accountKey, startMeat, spentToday, persist: execute);

        var universe = await ArbitrageScanner.BuildUniverseAsync(session, watchlistIds, refresh, ct).ConfigureAwait(false);
        var report = await ArbitrageScanner.ScanAsync(
            session, universe, startMeat, dayStartMeat, spentToday, ownStoreIds, ownStoreNames,
            scanOptions, refresh, clock, ct).ConfigureAwait(false);

        if (!autoBuy)
        {
            WriteJson(new
            {
                command = "arbitrage scan",
                readOnly = true,
                autoBuy = false,
                executed = false,
                role = role.ToString(),
                startMeat = report.StartMeat,
                dayStartMeat = report.DayStartMeat,
                budgets = report.Budgets,
                settings = report.Settings,
                universeCount = report.UniverseCount,
                items = report.Items,
                hits = report.Hits,
                skipped = report.Skipped
            });
            return 0;
        }

        if (report.Budgets.DayBudgetMeat <= 0 || report.Budgets.ItemBudgetMeat <= 0 || report.Hits.Count == 0)
        {
            if (!execute)
            {
                WriteJson(new
                {
                    command = "arbitrage scan",
                    readOnly = true,
                    autoBuy = true,
                    executed = false,
                    role = role.ToString(),
                    startMeat = report.StartMeat,
                    dayStartMeat = report.DayStartMeat,
                    budgets = report.Budgets,
                    settings = report.Settings,
                    universeCount = report.UniverseCount,
                    items = report.Items,
                    hits = report.Hits,
                    skipped = report.Skipped,
                    previews = Array.Empty<object>()
                });
                return 0;
            }

            WriteJson(new
            {
                command = "arbitrage scan",
                readOnly = false,
                autoBuy = true,
                executed = true,
                role = role.ToString(),
                startMeat = report.StartMeat,
                dayStartMeat = report.DayStartMeat,
                budgets = report.Budgets,
                settings = report.Settings,
                universeCount = report.UniverseCount,
                items = report.Items,
                hits = report.Hits,
                skipped = report.Skipped,
                purchases = Array.Empty<object>(),
                executions = Array.Empty<object>(),
                unitsBought = 0,
                meatSpent = 0L,
                unclear = false,
                auditPath = effectiveAuditPath
            });
            return 0;
        }

        var executorBudget = Math.Clamp(report.Budgets.DayBudgetMeat, ArbitrageLimits.MinBudget, ArbitrageLimits.MaxBudget);
        var executorSettings = new ItemArbitrageSettings
        {
            Budget = executorBudget,
            MeatReserve = Math.Clamp(report.Budgets.ReserveMeat, ArbitrageLimits.MinMeatReserve, ArbitrageLimits.MaxMeatReserve)
        };
        executorSettings.Validate();
        Func<string?>? dayRolloverCheck = execute
            ? () => dayMeatStore.CurrentGameDay != initialGameDay ? "KolDayChanged" : null
            : null;
        var executor = new ItemArbitrageExecutor(
            session, ledger, accountKey, executorSettings,
            beforeSendCheck: dayRolloverCheck,
            meatReserveOverride: report.Budgets.ReserveMeat);

        if (!execute)
        {
            var previews = new List<object>(report.Hits.Count);
            long cumulativePreviewed = 0;
            foreach (var hit in report.Hits)
            {
                if (hit.Plan is null) continue;
                var preview = await executor.PreviewAsync(hit.Plan, cumulativePreviewed, ct).ConfigureAwait(false);
                var previewedUnits = preview.Steps.Where(s => s.Status == ArbitrageStepStatus.Previewed).Sum(s => s.Quantity);
                var previewedCost = preview.Steps.Where(s => s.Status == ArbitrageStepStatus.Previewed).Sum(s => s.Step.Total);
                cumulativePreviewed = checked(cumulativePreviewed + previewedCost);
                previews.Add(new
                {
                    itemId = hit.ItemId,
                    name = hit.Name,
                    previewedUnits,
                    previewedCost,
                    steps = preview.Steps
                });
            }

            WriteJson(new
            {
                command = "arbitrage scan",
                readOnly = true,
                autoBuy = true,
                executed = false,
                role = role.ToString(),
                startMeat = report.StartMeat,
                dayStartMeat = report.DayStartMeat,
                budgets = report.Budgets,
                settings = report.Settings,
                universeCount = report.UniverseCount,
                items = report.Items,
                hits = report.Hits,
                skipped = report.Skipped,
                previews
            });
            return 0;
        }

        var purchases = new List<object>();
        var executions = new List<object>();
        var allSteps = new List<ArbitrageStepResult>();
        var unitsBought = 0;
        long meatSpent = 0;
        var unclear = false;

        foreach (var hit in report.Hits)
        {
            if (dayMeatStore.CurrentGameDay != initialGameDay)
            {
                var dayChangedSteps = (hit.Plan?.Steps ?? Array.Empty<ArbitrageStep>())
                    .Select(step => new ArbitrageStepResult(
                        step,
                        ArbitrageStepStatus.NotSent,
                        0,
                        0,
                        "KoL game day rolled over during execution; nothing was sent.",
                        new[] { "KolDayChanged" }))
                    .ToArray();
                allSteps.AddRange(dayChangedSteps);
                executions.Add(new
                {
                    itemId = hit.ItemId,
                    name = hit.Name,
                    unitsBought = 0,
                    meatSpent = 0L,
                    unclear = false,
                    steps = dayChangedSteps
                });
                break;
            }

            var remainingDayBudget = Math.Max(0, executorBudget - ledger.CountedToday(accountKey));
            var allowedForItem = Math.Min(report.Budgets.ItemBudgetMeat, remainingDayBudget);
            if (allowedForItem <= 0) continue;

            var liveMeat = await FreshMeatAsync(session, ct).ConfigureAwait(false);
            if (liveMeat <= report.Budgets.ReserveMeat) continue;

            var itemPlan = ArbitrageScanner.ReplanForExecution(
                hit, report.Budgets.ItemBudgetMeat, remainingDayBudget, liveMeat, report.Budgets.ReserveMeat,
                ownStoreIdStrings, ownStoreNames, scanOptions);
            if (itemPlan is null || !itemPlan.HasWork) continue;

            var run = await executor.ExecuteAsync(itemPlan, dayRolloverCheck, ct).ConfigureAwait(false);
            allSteps.AddRange(run.Steps);
            unitsBought += run.UnitsBought;
            meatSpent = checked(meatSpent + run.MeatSpent);

            foreach (var stepResult in run.Steps)
            {
                if (stepResult.Status != ArbitrageStepStatus.Purchased) continue;
                purchases.Add(new
                {
                    itemId = hit.ItemId,
                    name = hit.Name,
                    storeId = stepResult.Step.StoreId,
                    storeName = stepResult.Step.StoreName,
                    quantity = stepResult.Quantity,
                    unitPrice = stepResult.Step.UnitPrice,
                    spent = stepResult.Spent
                });
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"PURCHASE item={hit.ItemId} ({hit.Name}) qty={stepResult.Quantity} unit={stepResult.Step.UnitPrice} total={stepResult.Spent} store={stepResult.Step.StoreId}"));
            }

            executions.Add(new
            {
                itemId = hit.ItemId,
                name = hit.Name,
                unitsBought = run.UnitsBought,
                meatSpent = run.MeatSpent,
                unclear = run.Unclear,
                steps = run.Steps
            });

            if (run.Unclear)
            {
                unclear = true;
                break;
            }

            if (run.Steps.Any(s => s.Reasons.Contains("KolDayChanged", StringComparer.Ordinal)))
                break;
        }

        var hasGuardOrRefusalOrRejection = allSteps.Any(s =>
            s.Status == ArbitrageStepStatus.Rejected
            || (s.Status == ArbitrageStepStatus.NotSent
                && s.Reasons.Any(r => r is nameof(ActionDeniedException) or nameof(PurchaseStatus.Refused) or nameof(SessionExpiredException))));
        var exitCode = unclear ? 4 : (unitsBought == 0 && hasGuardOrRefusalOrRejection ? 3 : 0);

        WriteJson(new
        {
            command = "arbitrage scan",
            readOnly = false,
            autoBuy = true,
            executed = true,
            role = role.ToString(),
            startMeat = report.StartMeat,
            dayStartMeat = report.DayStartMeat,
            budgets = report.Budgets,
            settings = report.Settings,
            universeCount = report.UniverseCount,
            items = report.Items,
            hits = report.Hits,
            skipped = report.Skipped,
            purchases,
            executions,
            unitsBought,
            meatSpent,
            unclear,
            auditPath = effectiveAuditPath
        });
        return exitCode;
    }

    private static T ArbitrageNumber<T>(string[] args, string name, T fallback) where T : struct, IParsable<T>
    {
        var text = GetOption(args, name);
        if (text is null) return fallback;
        return T.TryParse(text.Replace("_", ""), CultureInfo.InvariantCulture, out var value)
            ? value : throw new ArgumentException($"{name} needs a number.");
    }

    private static async Task<int> ArbitragePlanOrBuyAsync(string[] args, bool buy)
    {
        var itemId = ArbitrageNumber(args, "--item", 0);
        if (itemId <= 0) throw new ArgumentException("--item ITEM_ID is missing.");
        var role = ParseRole(GetOption(args, "--role") ?? "mallbot");
        var settings = new ItemArbitrageSettings
        {
            MaxPrice = ArbitrageNumber<long>(args, "--max-price", 0) is > 0 and var mp ? mp : null,
            ReferencePrice = ArbitrageNumber<long>(args, "--reference-price", 0) is > 0 and var rp ? rp : null,
            MarginPercent = ArbitrageNumber(args, "--margin", ArbitrageLimits.DefaultMarginPercent),
            MallTaxPercent = ArbitrageNumber(args, "--tax", ArbitrageLimits.DefaultMallTaxPercent),
            Budget = ArbitrageNumber(args, "--budget", ArbitrageLimits.DefaultBudget),
            MeatReserve = ArbitrageNumber(args, "--reserve", ArbitrageLimits.DefaultMeatReserve),
            UnitsPerRun = ArbitrageNumber(args, "--units", ArbitrageLimits.DefaultUnitsPerRun)
        };
        settings.Validate();

        var execute = buy && HasFlag(args, "--execute");
        var then = GetOption(args, "--then");
        long listPrice = 0;
        AccountRole? sendTo = null;
        if (then is not null)
        {
            if (!buy) throw new ArgumentException("--then belongs to 'arbitrage buy'.");
            var thenIndex = Array.FindIndex(args, a => a.Equals("--then", StringComparison.OrdinalIgnoreCase));
            switch (then.ToLowerInvariant())
            {
                case "list":
                    listPrice = ArbitrageNumber<long>(args, "--price", 0);
                    if (listPrice < 1) throw new ArgumentException("--then list needs --price N.");
                    if (listPrice > int.MaxValue)
                        throw new ArgumentException($"--price {listPrice:N0} is too high: the shop API takes at most {int.MaxValue:N0}. Nothing was bought.");
                    break;
                case "send-to":
                    var target = thenIndex + 2 < args.Length ? args[thenIndex + 2] : null;
                    sendTo = ParseRole(target ?? throw new ArgumentException("--then send-to needs main or mallbot."));
                    if (sendTo == role) throw new ArgumentException("--then send-to must name the other account; transfers go only between your own two accounts.");
                    break;
                default:
                    throw new ArgumentException("--then must be 'list --price N' or 'send-to main|mallbot'.");
            }
        }
        string? token = GetOption(args, "--approval-token");
        if (execute && !await AgentGuard.ApprovalTokenValidAsync(token).ConfigureAwait(false))
            throw new ArgumentException("The supplied approval token is missing or does not match the stored approval token. Nothing was sent.");

        var refresh = HasFlag(args, "--refresh");
        var (client, session) = await OpenAsync(role);
        await using var _ = client;
        await using var __ = session;
        var meat = await FreshMeatAsync(session, CancellationToken.None);
        var accounts = await client.Accounts.ListAsync();
        var ownNames = accounts.Select(a => a.PlayerName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ownIds = accounts.Where(a => a.PlayerId.HasValue)
            .Select(a => a.PlayerId!.Value.ToString(CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        var plan = await ItemArbitrageService.PlanAsync(session, itemId, settings, meat, ownNames, refresh, ownStoreIds: ownIds);
        if (!buy)
        {
            WriteJson(new { command = "arbitrage plan", readOnly = true, role = role.ToString(), meat, settings, plan });
            return 0;
        }

        var ledger = new ArbitrageSpendLedger(client.Options.StateDirectory is { } state
            ? Path.Combine(state, "arbitrage-ledger.json") : ArbitrageSpendLedger.DefaultPath());
        var executor = new ItemArbitrageExecutor(session, ledger, role.ToString(), settings);
        if (!execute)
        {
            var preview = await executor.PreviewAsync(plan);
            WriteJson(new { command = "arbitrage buy", readOnly = true, executed = false, role = role.ToString(), meat, plan, preview });
            return 0;
        }

        var run = await executor.ExecuteAsync(plan);
        object? followUp = null;
        if (run.UnitsBought > 0 && run.Unclear)
            followUp = new { skipped = true, reason = "A purchase is unclear; check the account before listing or sending." };
        else if (run.UnitsBought > 0 && listPrice > 0)
        {
            var listed = (await session.Shop.GetListingsAsync(refresh: true)).FirstOrDefault(x => x.Item.Id == itemId);
            if (listed is not null)
                followUp = new { list = "skipped", reason = $"Already listed at {listed.Price:N0}; KoL only lists items that are not listed yet." };
            else
            {
                var result = await session.Shop.AddAsync(itemId, run.UnitsBought, listPrice);
                followUp = new { list = result.Status == ActionStatus.Done ? "listed" : "not listed", quantity = run.UnitsBought, price = (int)listPrice,
                    Message = result.Rejection };
            }
        }
        else if (run.UnitsBought > 0 && sendTo is { } to)
        {
            // The recipient is the name KoL itself reports for the other account's live session, never a stored name.
            string recipient;
            await using (var other = await client.OpenAsync(AccountIdOf(to)))
                recipient = (await other.Character.GetStatusAsync(refresh: true)).PlayerName;
            if (string.IsNullOrWhiteSpace(recipient))
                throw new InvalidOperationException("The other account's player name could not be read; nothing was sent.");
            var outcome = await session.Mail.SendAsync(new MailMessage(recipient, "Sent with KoLibri.")
            {
                Items = new[] { new InventoryItem(itemId, plan.ItemName ?? itemId.ToString(CultureInfo.InvariantCulture), run.UnitsBought) }
            });
            // Unconfirmed: the mail may have arrived; never report it as not sent.
            followUp = new { sendTo = to.ToString(), quantity = run.UnitsBought, sent = outcome.Status == MailSendStatus.Sent,
                unconfirmed = outcome.Status == MailSendStatus.Unclear };
        }
        WriteJson(new { command = "arbitrage buy", executed = true, role = role.ToString(), unitsBought = run.UnitsBought,
            meatSpent = run.MeatSpent, unclear = run.Unclear, steps = run.Steps, followUp });
        return run.Unclear ? 4 : 0;
    }
}
