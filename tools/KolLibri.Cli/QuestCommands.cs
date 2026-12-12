using System.Globalization;
using System.Text.RegularExpressions;
using KoLibri;
using KoLibri.Safety;

// `kolibri quest council|boss|tiles`: the story steps Mallbot had to do by hand through the relay (2026-12-12).
// Every command previews without --execute; live it needs --execute --approval-token (and the agent guard, like every write).
// The requests are a fixed table (QuestRequests): nothing else can be sent from here.
internal static partial class KolibriCli
{
    /// <summary>The only requests `kolibri quest` may send: page, optional action, whether the session hash goes along, and where a redirect may lead.</summary>
    internal static class QuestRequests
    {
        /// <summary>A page a redirect may lead to, with the only query keys it may carry.</summary>
        internal sealed record Redirect(string Page, params string[] Keys);

        internal sealed record Rule(string Page, string? Action, bool Pwd, string What, params Redirect[] Redirects);

        // `ireallymeanit` is the timestamp KoL puts on the fight page it redirects a started fight to; it changes nothing by itself.
        private static readonly Redirect FightPage = new("fight.php", "ireallymeanit");

        internal static readonly Rule Council = new("council.php", null, false, "visit the Council of Loathing (accept/hand in quests)");
        internal static readonly Rule IslandWarBoss = new("bigisland.php", "bossfight", true, "start the Island War boss fight", FightPage);
        internal static readonly Rule GoblinKing = new("cobbsknob.php", "throneroom", false, "enter the Goblin King's throne room", FightPage);
        internal static readonly Rule TilesPage = new("tiles.php", null, false, "read the Hidden Temple tile puzzle");
        internal static readonly Rule TilesJump = new("tiles.php", "jump", false, "jump on a tile of the Hidden Temple puzzle", new Redirect("tiles.php"), new Redirect("choice.php"));

        internal static readonly IReadOnlyList<Rule> All = [Council, IslandWarBoss, GoblinKing, TilesPage, TilesJump];

        /// <summary>Throws unless <paramref name="page"/>/<paramref name="query"/> is exactly one of the rules (no extra parameters).</summary>
        internal static Rule Ensure(string page, IReadOnlyDictionary<string, string> query)
        {
            var action = query.TryGetValue("action", out var a) ? a : null;
            var rule = All.FirstOrDefault(r => r.Page.Equals(page, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Action, action, StringComparison.Ordinal));
            if (rule is null)
                throw new InvalidOperationException($"'quest' may not send {page}{(action is null ? "" : "?action=" + action)}. Nothing was sent.");
            var allowedKeys = new HashSet<string>(StringComparer.Ordinal);
            if (rule.Action is not null) allowedKeys.Add("action");
            if (rule.Pwd) allowedKeys.Add("pwd");
            if (rule == TilesJump) allowedKeys.Add("whichtile");
            if (query.Keys.Any(k => !allowedKeys.Contains(k)))
                throw new InvalidOperationException($"'quest' may not send extra parameters to {page}. Nothing was sent.");
            return rule;
        }

        /// <summary>Throws <see cref="QuestRedirectRefusedException"/> unless KoL's redirect from <paramref name="rule"/>'s request leads to a page the step may reach.</summary>
        internal static void EnsureRedirect(Rule rule, Uri destination)
        {
            var path = destination.AbsolutePath.TrimStart('/');
            var keys = destination.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => Uri.UnescapeDataString(pair.Split('=', 2)[0])).ToArray();
            var allowed = rule.Redirects.FirstOrDefault(r => r.Page.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (allowed is null || keys.Any(k => !allowed.Keys.Contains(k, StringComparer.Ordinal)))
                throw new QuestRedirectRefusedException(rule.Page, path);
        }
    }

    /// <summary>KoL redirected a quest request somewhere the step may not go; the request to that destination was not sent.</summary>
    internal sealed class QuestRedirectRefusedException(string from, string to)
        : InvalidOperationException($"KoL redirected {from} to '{to}', which 'quest' may not follow. The first request was sent; nothing was sent to the redirect target.")
    {
        public string From { get; } = from;
        public string To { get; } = to;
    }

    /// <summary>The one place `quest` sends a request: allowlist first (request and every redirect), then the session (guard, rate limit, audit).</summary>
    private static async Task<Page> QuestGetAsync(KolibriSession session, string page, Dictionary<string, string> query)
    {
        var rule = QuestRequests.Ensure(page, query);
        if (rule.Pwd) query["pwd"] = await session.GetPasswordHashAsync().ConfigureAwait(false);
        return await session.GetPageAsync(page, query, RequestLane.Action, CancellationToken.None, destination => QuestRequests.EnsureRedirect(rule, destination)).ConfigureAwait(false);
    }

    private static async Task<int> QuestCommandAsync(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0]) || HasFlag(args, "--help"))
        {
            PrintQuestHelp(Console.Out);
            return 0;
        }
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "council" => await QuestCouncilAsync(args[1..]),
                "boss" => await QuestBossAsync(args[1..]),
                "tiles" => await QuestTilesAsync(args[1..]),
                _ => Fail($"Unknown quest command: {args[0]}")
            };
        }
        catch (QuestRedirectRefusedException refused)
        {
            WriteJson(new
            {
                command = $"quest {args[0].ToLowerInvariant()}", executed = true, outcome = "RedirectRefused", redirectFrom = refused.From, redirectTo = refused.To,
                message = refused.Message, nextCommand = $"kolibri adventure inspect --role {RoleName(ParseRole(GetOption(args, "--role") ?? "main"))}"
            });
            return 4; // the first request was sent: the account state is unclear, inspect it
        }
    }

    internal static void PrintQuestHelp(TextWriter w)
    {
        w.WriteLine("  quest council --role R [--execute --approval-token TOKEN]   visit council.php (take/hand in quests), shows the text and items gained");
        w.WriteLine("  quest boss --role R --kind island-war|goblin-king [--fight-action attack|skill:ID|item:ID|run] [--max-fight-rounds N] [--min-hp-percent N] [--expect-monster TEXT]");
        w.WriteLine("             [--execute --approval-token TOKEN]   start the boss (bigisland.php?action=bossfight | cobbsknob.php?action=throneroom) and fight it to the end");
        w.WriteLine("             goblin-king needs the Harem Girl Disguise worn with the Knob Goblin Perfume effect, or the Elite Guard Uniform worn with a Knob cake; the preview checks that");
        w.WriteLine("             nothing may be open before the start; only a fight against the expected boss is played (exit 4 otherwise)");
        w.WriteLine("  quest tiles --role R [--execute --approval-token TOKEN]   solve the Hidden Temple tile puzzle (BANANAS, bottom to top); stops at Squish! (exit 3)");
        w.WriteLine("      previews send nothing (goblin-king reads status, worn items and inventory); exit 0 ok, 2 usage, 3 refused/lost/Squish/redirect refused, 4 fight or choice open / unclear");
    }

    // ------------------------------------------------------------------ shared

    private sealed record QuestSession(KolibriClient Client, KolibriSession Session, AuditJournal Audit) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync().ConfigureAwait(false);
            await Client.DisposeAsync().ConfigureAwait(false);
            Audit.Dispose();
        }
    }

    /// <summary>Approval first (nothing is opened or sent without it), then a fresh session with the audit journal attached.</summary>
    private static async Task<QuestSession> OpenQuestSessionAsync(string[] args, AccountRole role, string what)
    {
        await RequireManualApprovalAsync(args, what);
        var stateDir = ConfiguredStateDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoLibri");
        var audit = new AuditJournal(Path.Combine(stateDir, "audit.jsonl"));
        try
        {
            var (client, session) = await OpenAsync(role, audit).ConfigureAwait(false);
            audit.Attach(session.Events);
            try { await session.Character.GetStatusAsync(refresh: true).ConfigureAwait(false); }
            catch
            {
                await session.DisposeAsync().ConfigureAwait(false);
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new QuestSession(client, session, audit);
        }
        catch
        {
            audit.Dispose();
            throw;
        }
    }

    private static readonly Regex AcquireItem = new(
        @"You acquire (?<kind>an item|an effect|\d[\d,]*\s+items?|a?n?\s*[a-z]*)\s*:?\s*<b>(?<name>[^<]+)</b>(?:\s*\((?<qty>[\d,]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingCount = new(@"^(?<n>\d[\d,]*)\s+(?<name>\S.*)$", RegexOptions.CultureInvariant);

    private static int? QuantityOf(string text)
        => int.TryParse(text.Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    /// <summary>"You acquire an item: &lt;b&gt;X&lt;/b&gt;" and "...&lt;b&gt;X&lt;/b&gt; (3)" of a page, effects apart.</summary>
    internal static (object[] Items, string[] Effects) AcquiredOnPage(string html)
    {
        var items = new List<object>();
        var effects = new List<string>();
        foreach (Match m in AcquireItem.Matches(html))
        {
            var name = System.Net.WebUtility.HtmlDecode(m.Groups["name"].Value).Trim();
            if (m.Groups["kind"].Value.Contains("effect", StringComparison.OrdinalIgnoreCase)) { effects.Add(name); continue; }
            var qty = QuantityOf(m.Groups["qty"].Value) ?? QuantityOf(Regex.Match(m.Groups["kind"].Value, @"^\d[\d,]*").Value);
            // KoL stacks as "You acquire <b>2 inflammable leaves</b>": the count leads the bold name.
            if (qty is null && LeadingCount.Match(name) is { Success: true } lead)
            {
                qty = QuantityOf(lead.Groups["n"].Value);
                name = lead.Groups["name"].Value;
            }
            qty ??= 1;
            items.Add(new { name, quantity = qty.Value });
        }
        return (items.ToArray(), effects.ToArray());
    }

    // ------------------------------------------------------------------ council

    private static async Task<int> QuestCouncilAsync(string[] args)
    {
        StrictOptions.Only(args, ["--role", "--approval-token"], ["--execute"]);
        var role = StrictOptions.Role(args);
        if (!HasFlag(args, "--execute"))
        {
            WriteJson(new
            {
                command = "quest council", readOnly = true, previewOnly = true, executed = false, approvalRequired = true, role = role.ToString(),
                requests = new[] { "GET council.php" },
                note = "Preview only; nothing was sent. Add --execute and --approval-token to visit the Council (quests are taken or handed in there)."
            });
            return 0;
        }
        await using var quest = await OpenQuestSessionAsync(args, role, "Visiting the Council");
        var page = await QuestGetAsync(quest.Session, "council.php", new Dictionary<string, string>());
        var (items, effects) = AcquiredOnPage(page.Html);
        WriteJson(new
        {
            command = "quest council", readOnly = false, executed = true, role = role.ToString(),
            title = PageText.Title(page.Html), text = PageText.Plain(page.Html), acquired = items, effects
        });
        return 0;
    }

    // ------------------------------------------------------------------ boss

    private static readonly (string Name, int[] Parts)[] KingOutfits =
    [
        ("Knob Goblin Harem Girl Disguise", [306, 305]),
        ("Knob Goblin Elite Guard Uniform", [308, 310, 309])
    ];

    private const int KnobGoblinPerfumeEffect = 9;
    private const int KnobCakeItem = 4942;

    /// <summary>
    /// Which throne-room outfit is worn (by item ids) and whether its way in is open: the Harem Girl Disguise needs the Knob Goblin Perfume effect,
    /// the Elite Guard Uniform needs a Knob cake (<paramref name="knobCakes"/>, null = could not be read). Pure.
    /// </summary>
    internal static object GoblinKingPrerequisites(IEnumerable<int> wornItemIds, IEnumerable<ActiveEffect> effects, int? knobCakes, out bool outfitWorn)
    {
        var worn = wornItemIds.ToHashSet();
        var outfit = KingOutfits.FirstOrDefault(o => o.Parts.All(worn.Contains)).Name;
        var perfume = effects.Any(e => e.Id == KnobGoblinPerfumeEffect || e.Name.Contains("Knob Goblin Perfume", StringComparison.OrdinalIgnoreCase));
        var warnings = new List<string>();
        if (outfit is null) warnings.Add("Neither the Knob Goblin Harem Girl Disguise (veil + pants) nor the Knob Goblin Elite Guard Uniform (helm, polearm, pants) is worn.");
        else if (outfit.Contains("Harem", StringComparison.Ordinal) && !perfume) warnings.Add("The Harem Girl Disguise needs the Knob Goblin Perfume effect, which is not active.");
        else if (outfit.Contains("Elite", StringComparison.Ordinal))
        {
            if (knobCakes is null) warnings.Add("The Elite Guard Uniform needs a Knob cake; the inventory could not be read, so this is unverified.");
            else if (knobCakes == 0) warnings.Add("The Elite Guard Uniform needs a Knob cake, and there is none in the inventory.");
        }
        // "Worn" means the way in can be used: a Harem disguise without perfume, or an Elite uniform with no Knob cake at all, is refused
        // before anything is sent. An unreadable cake count stays allowed (warning only).
        outfitWorn = outfit is not null
            && !(outfit.Contains("Harem", StringComparison.Ordinal) && !perfume)
            && !(outfit.Contains("Elite", StringComparison.Ordinal) && knobCakes == 0);
        return new
        {
            outfit, perfumeActive = perfume, knobCakes, accessVia = outfit is null ? null : outfit.Contains("Harem", StringComparison.Ordinal) ? "perfume" : "knob cake",
            warnings = warnings.ToArray(), ready = outfit is not null && warnings.Count == 0
        };
    }

    /// <summary>The monsters a boss start may fight: a fight against anything else is never fought by `quest boss` (substring, case-insensitive).</summary>
    internal static string[] ExpectedBossMonsters(string kind) => kind == "island-war" ? ["Wisniewski", "The Man"] : ["Goblin King"];

    private static async Task<int> QuestBossAsync(string[] args)
    {
        StrictOptions.Only(args, ["--role", "--kind", "--approval-token", "--fight-action", "--max-fight-rounds", "--min-hp-percent", "--expect-monster"], ["--execute"]);
        var role = StrictOptions.Role(args);
        var kind = (StrictOptions.Value(args, "--kind") ?? throw new ArgumentException("quest boss requires --kind island-war|goblin-king.")).ToLowerInvariant();
        if (kind is not ("island-war" or "goblin-king"))
            throw new ArgumentException($"--kind '{kind}' is not island-war or goblin-king.");
        var actionText = StrictOptions.Value(args, "--fight-action") ?? DefaultFightAction;
        var action = ParseFightAction(actionText);
        var maxRounds = StrictOptions.Int(args, "--max-fight-rounds", DefaultMaxFightRounds, 1, int.MaxValue);
        var minHp = StrictOptions.Int(args, "--min-hp-percent", DefaultMinHpPercent, 0, 100);
        var expected = StrictOptions.Value(args, "--expect-monster") is { Length: > 0 } custom ? new[] { custom } : ExpectedBossMonsters(kind);
        var request = kind == "island-war" ? "GET bigisland.php?action=bossfight&pwd=…" : "GET cobbsknob.php?action=throneroom";

        if (!HasFlag(args, "--execute"))
        {
            object? prerequisites = null;
            if (kind == "goblin-king")
            {
                // Reads only (status and worn items); the request itself is not sent.
                var (client, session) = await OpenReadOnlyNoReconnectAsync(role);
                await using var _ = client;
                await using var __ = session;
                prerequisites = (await CheckGoblinKingAsync(session)).Document;
            }
            WriteJson(new
            {
                command = "quest boss", readOnly = true, previewOnly = true, executed = false, approvalRequired = true, role = role.ToString(), kind,
                requests = new[] { request }, fightAction = actionText, maxFightRounds = maxRounds, minHpPercent = minHp, expectedMonster = expected, prerequisites,
                note = "Preview only; nothing was sent. Add --execute and --approval-token to start the fight; an open fight is fought to the end with the fight action."
            });
            return 0;
        }

        await using var quest = await OpenQuestSessionAsync(args, role, "Starting the boss fight");
        var session2 = quest.Session;
        object? checkedPrerequisites = null;
        if (kind == "goblin-king")
        {
            var check = await CheckGoblinKingAsync(session2);
            checkedPrerequisites = check.Document;
            if (!check.OutfitWorn)
            {
                WriteJson(new
                {
                    command = "quest boss", executed = false, role = role.ToString(), kind, outcome = "Refused", prerequisites = checkedPrerequisites,
                    message = "The throne room needs the Harem Girl Disguise with the Knob Goblin Perfume effect, or the Elite Guard Uniform with a Knob cake. Nothing was sent. See prerequisites.warnings."
                });
                return 3;
            }
        }

        // Nothing may be open before the boss starts: a fight or choice left over from earlier is not ours to play (and an unreadable state is not "free").
        var before = await DetectOpenAsync(session2);
        if (before.Kind != "None")
        {
            WriteJson(new
            {
                command = "quest boss", readOnly = true, executed = false, role = role.ToString(), kind, outcome = before.IsUnavailable ? "Unclear" : "AlreadyOpen",
                message = before.IsUnavailable ? before.Message : $"{before.Message} The boss was not started and no fight action was sent.",
                openFight = before.IsUnavailable ? (bool?)null : before.Kind == "Fight", openChoice = before.Kind == "Choice" ? OpenChoiceDocument(before, role) : null,
                prerequisites = checkedPrerequisites,
                nextCommand = before.Choice is { } pending ? NextCommandFor(pending, role) : before.Kind == "Fight" ? FightCommand(role, actionText, true, maxRounds, minHp) : $"kolibri adventure inspect --role {RoleName(role)}"
            });
            return 4;
        }

        var page = kind == "island-war"
            ? await QuestGetAsync(session2, "bigisland.php", new Dictionary<string, string> { ["action"] = "bossfight" })
            : await QuestGetAsync(session2, "cobbsknob.php", new Dictionary<string, string> { ["action"] = "throneroom" });
        var (items, effects) = AcquiredOnPage(page.Html);
        // The start answer decides: the same fight parser as `adventure`, and the first fight action belongs to this very page.
        var started = session2.Adventure.Interpret(page);
        FightResult? fought = null;
        string outcome;
        var strategy = new CliCombatStrategy(action, minHp);
        switch (started)
        {
            case FightEncounter open when !expected.Any(e => open.MonsterName.Contains(e, StringComparison.OrdinalIgnoreCase)):
                outcome = "UnexpectedMonster";
                break;
            case FightEncounter:
                fought = await session2.Adventure.FightToEndAsync(strategy, maxRounds, CancellationToken.None);
                outcome = fought.Outcome switch
                {
                    FightOutcome.Won => "Won",
                    FightOutcome.Lost => "Lost",
                    FightOutcome.RanAway => "RanAway",
                    FightOutcome.Stopped => "Open",
                    _ => "Unknown"
                };
                break;
            case FinishedFightEncounter done:
                outcome = done.Result.Outcome switch { FightOutcome.Won => "Won", FightOutcome.Lost => "Lost", FightOutcome.RanAway => "RanAway", _ => "Unknown" };
                break;
            case ChoiceEncounter:
                outcome = "OpenChoice";
                break;
            default:
                outcome = "NoFight";
                break;
        }

        // What is open now (one read): an ended fight can leave a choice or the next fight behind. Decides openFight, nextCommand and the exit code together.
        OpenState? after = outcome is "Won" or "Lost" or "RanAway" or "NoFight" ? await DetectOpenAsync(session2) : null;
        if (outcome == "NoFight" && after is { Kind: "Fight" or "Choice" } or { IsUnavailable: true }) outcome = "Unclear";
        var openFightNow = outcome switch
        {
            "Open" or "UnexpectedMonster" => (bool?)true,
            "Unknown" => null,
            "Unclear" => after!.IsUnavailable ? null : after.Kind == "Fight",
            _ => after is null ? false : after.IsUnavailable ? null : after.Kind == "Fight"
        };
        var choice = outcome == "OpenChoice" ? OpenState.From(started) : after is { Kind: "Choice" } ? after : null;
        var followUp = outcome is "Won" or "RanAway" && (openFightNow != false || choice is not null);
        var stopReason = outcome == "Open" ? strategy.StopReason ?? "FightRoundLimitReached" : null;
        var finishedWithText = outcome is "Won" or "Lost" or "NoFight" or "Unclear" or "UnexpectedMonster";
        WriteJson(new
        {
            command = "quest boss", readOnly = false, executed = true, role = role.ToString(), kind, request, outcome,
            message = outcome switch
            {
                "Won" when followUp => "The boss fight is won, but something is open afterwards (see openFight/openChoice).",
                "Won" => "The boss fight is won.",
                "Lost" => "The boss fight was lost.",
                "RanAway" => "The fight was left (run away).",
                "Open" => $"The fight is still open ({stopReason}); finish it with the next command.",
                "OpenChoice" => "A choice is open now.",
                "UnexpectedMonster" => $"The boss start opened a fight against '{(started as FightEncounter)?.MonsterName}', not the expected boss; no fight action was sent.",
                "Unclear" => "The boss start gave no fight page, but the account state is not clear; no fight action was sent. Check with `adventure inspect`.",
                "NoFight" => "The request did not start a fight (no fight or choice is open).",
                _ => "The state could not be read; check with `adventure inspect`."
            },
            monster = fought?.MonsterName ?? MonsterOf(started), stopReason, rounds = fought?.Rounds.Select(RoundDocument).ToArray(),
            acquired = items, effects, items = fought is null ? null : ItemsDocument(fought.Items), meat = fought?.Meat,
            prerequisites = checkedPrerequisites, openFight = openFightNow, openChoice = choice is null ? null : OpenChoiceDocument(choice, role),
            text = finishedWithText ? PageText.Plain(page.Html, 800) : null,
            nextCommand = openFightNow == true ? FightCommand(role, actionText, true, maxRounds, minHp)
                : choice?.Choice is { } c ? NextCommandFor(c, role)
                : openFightNow is null || outcome is "Unknown" or "Unclear" ? $"kolibri adventure inspect --role {RoleName(role)}" : null
        });
        if (outcome is "Lost" or "NoFight") return 3;
        if (outcome is "Won" or "RanAway") return followUp ? 4 : 0;
        return 4;
    }

    private static async Task<(object Document, bool OutfitWorn)> CheckGoblinKingAsync(KolibriSession session)
    {
        var status = await session.Character.GetStatusAsync(refresh: true);
        var equipment = await session.Inventory.GetEquipmentAsync(refresh: false);
        int? cakes = null;
        try { cakes = (await session.Inventory.GetAsync(refresh: true)).Count(new ItemRef(KnobCakeItem)); }
        catch (Exception e) when (e is KolibriException or HttpRequestException or TaskCanceledException) { }
        var document = GoblinKingPrerequisites(equipment.Slots.Values.Where(i => i is not null).Select(i => i!.Value.Id), status.Effects, cakes, out var worn);
        return (document, worn);
    }

    // ------------------------------------------------------------------ tiles

    private const string TilesSolution = "BANANAS";
    private const int TilesRows = 7;
    private const int TilesColumns = 9;
    private const int TilesMaxJumps = 8;

    private static readonly Regex TileCell = new(
        @"<td class='(?<cls>cell|cell greyed)'(?:(?!<td\b).)*?'Tile labeled ""(?<letter>.)""'>(?:</a>)?</td>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>The tile board of tiles.php: letters per row (top to bottom) and the row whose cells are active (not greyed).</summary>
    internal sealed record TileBoard(char[][] Rows, int ActiveRow);

    /// <summary>
    /// Reads the 7x9 board in document order: exactly one row of nine active cells, every other row nine greyed ones;
    /// null for anything else (a mixed row, two active rows, no active row, a different cell count).
    /// </summary>
    internal static TileBoard? ParseTiles(string html)
    {
        var cells = TileCell.Matches(html);
        if (cells.Count != TilesRows * TilesColumns) return null;
        var rows = new char[TilesRows][];
        for (var r = 0; r < TilesRows; r++) rows[r] = new char[TilesColumns];
        var activeCells = new int[TilesRows];
        for (var i = 0; i < cells.Count; i++)
        {
            var (row, column) = Math.DivRem(i, TilesColumns);
            rows[row][column] = cells[i].Groups["letter"].Value[0];
            if (cells[i].Groups["cls"].Value == "cell") activeCells[row]++;
        }
        var activeRows = Enumerable.Range(0, TilesRows).Where(r => activeCells[r] > 0).ToArray();
        return activeRows.Length == 1 && activeCells[activeRows[0]] == TilesColumns ? new TileBoard(rows, activeRows[0]) : null;
    }

    private static readonly Regex Choice125 = new(
        @"<input\b[^>]*\bname\s*=\s*[""']?whichchoice[""']?[^>]*\bvalue\s*=\s*[""']?125\b|<input\b[^>]*\bvalue\s*=\s*[""']?125[""']?[^>]*\bname\s*=\s*[""']?whichchoice\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The solved page: the riddle's final choice (125) is open on it, not just its title mentioned.</summary>
    internal static bool IsSolvedTilesPage(string html)
        => html.Contains("No Visible Means of Support", StringComparison.OrdinalIgnoreCase) && Choice125.IsMatch(html);

    /// <summary>The next click: the letter of the active row (bottom row = B ... top row = S) and its column, or null if the row lacks it.</summary>
    internal static (int Row, char Letter, int Column)? NextTile(TileBoard board)
    {
        var letter = TilesSolution[TilesRows - 1 - board.ActiveRow];
        var column = Array.IndexOf(board.Rows[board.ActiveRow], letter);
        return column < 0 ? null : (board.ActiveRow, letter, column);
    }

    private static async Task<int> QuestTilesAsync(string[] args)
    {
        StrictOptions.Only(args, ["--role", "--approval-token"], ["--execute"]);
        var role = StrictOptions.Role(args);
        if (!HasFlag(args, "--execute"))
        {
            WriteJson(new
            {
                command = "quest tiles", readOnly = true, previewOnly = true, executed = false, approvalRequired = true, role = role.ToString(),
                requests = new[] { "GET tiles.php", $"up to {TilesMaxJumps} x GET tiles.php?action=jump&whichtile=<0-8>" },
                solution = TilesSolution,
                note = "Preview only; nothing was sent. Add --execute and --approval-token to solve the puzzle (stops at once on Squish!)."
            });
            return 0;
        }

        await using var quest = await OpenQuestSessionAsync(args, role, "Solving the tile puzzle");
        var clicks = new List<object>();
        var page = await QuestGetAsync(quest.Session, "tiles.php", new Dictionary<string, string>());
        for (var jump = 0; ; jump++)
        {
            var html = page.Html;
            // Squish first: a page that says both is a failure, never a solved puzzle.
            if (html.Contains("Squish!", StringComparison.Ordinal))
                return TilesResult(role, "Squish", "Squish! A wrong tile was hit; stopped at once.", clicks, html, null, 3);
            if (IsSolvedTilesPage(html))
                return TilesResult(role, "Solved", "The puzzle is solved: choice 125 (No Visible Means of Support) is open.", clicks, html,
                    $"kolibri choice submit --role {RoleName(role)} --choice 125 --option 3 --execute --approval-token <token>", 0);
            var board = ParseTiles(html);
            if (board is null)
                return TilesResult(role, "Unparsed", "The page is not the 7x9 tile puzzle (or not exactly one fully active row); nothing more was sent.", clicks, html,
                    $"kolibri choice pending --role {RoleName(role)}", 4);
            if (NextTile(board) is not { } next)
                return TilesResult(role, "MissingLetter", $"The active row {board.ActiveRow + 1} has no tile '{TilesTarget(board)}'; nothing more was sent.", clicks, html, null, 4);
            if (jump >= TilesMaxJumps)
                return TilesResult(role, "NotSolved", $"Not solved after {TilesMaxJumps} jumps; stopped.", clicks, html, null, 4);

            clicks.Add(new { row = next.Row + 1, letter = next.Letter.ToString(), column = next.Column });
            page = await QuestGetAsync(quest.Session, "tiles.php", new Dictionary<string, string>
            {
                ["action"] = "jump",
                ["whichtile"] = next.Column.ToString(CultureInfo.InvariantCulture)
            });
        }
    }

    private static char TilesTarget(TileBoard board) => TilesSolution[TilesRows - 1 - board.ActiveRow];

    private static int TilesResult(AccountRole role, string outcome, string message, List<object> clicks, string html, string? nextCommand, int code)
    {
        WriteJson(new
        {
            command = "quest tiles", readOnly = false, executed = true, role = role.ToString(), outcome, message, jumps = clicks.Count, clicks,
            text = PageText.Plain(html, 600), nextCommand
        });
        return code;
    }
}
