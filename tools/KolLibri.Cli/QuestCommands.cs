using System.Globalization;
using System.Text.RegularExpressions;
using KoLibri;
using KoLibri.Safety;

// `kolibri quest council|boss|tiles`: the story steps Mallbot had to do by hand through the relay (2026-12-12).
// Every command previews without --execute; live it needs --execute --approval-token (and the agent guard, like every write).
// The requests are a fixed table (QuestRequests): nothing else can be sent from here.
internal static partial class KolibriCli
{
    /// <summary>The only requests `kolibri quest` may send: page, optional action, whether the session hash goes along.</summary>
    internal static class QuestRequests
    {
        internal sealed record Rule(string Page, string? Action, bool Pwd, string What);

        internal static readonly Rule Council = new("council.php", null, false, "visit the Council of Loathing (accept/hand in quests)");
        internal static readonly Rule IslandWarBoss = new("bigisland.php", "bossfight", true, "start the Island War boss fight");
        internal static readonly Rule GoblinKing = new("cobbsknob.php", "throneroom", false, "enter the Goblin King's throne room");
        internal static readonly Rule TilesPage = new("tiles.php", null, false, "read the Hidden Temple tile puzzle");
        internal static readonly Rule TilesJump = new("tiles.php", "jump", false, "jump on a tile of the Hidden Temple puzzle");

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
    }

    /// <summary>The one place `quest` sends a request: allowlist first, then the session (guard, rate limit, audit).</summary>
    private static async Task<Page> QuestGetAsync(KolibriSession session, string page, Dictionary<string, string> query)
    {
        var rule = QuestRequests.Ensure(page, query);
        if (rule.Pwd) query["pwd"] = await session.GetPasswordHashAsync().ConfigureAwait(false);
        return await session.GetPageAsync(page, query, RequestLane.Action).ConfigureAwait(false);
    }

    private static async Task<int> QuestCommandAsync(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0]) || HasFlag(args, "--help"))
        {
            PrintQuestHelp(Console.Out);
            return 0;
        }
        return args[0].ToLowerInvariant() switch
        {
            "council" => await QuestCouncilAsync(args[1..]),
            "boss" => await QuestBossAsync(args[1..]),
            "tiles" => await QuestTilesAsync(args[1..]),
            _ => Fail($"Unknown quest command: {args[0]}")
        };
    }

    internal static void PrintQuestHelp(TextWriter w)
    {
        w.WriteLine("  quest council --role R [--execute --approval-token TOKEN]   visit council.php (take/hand in quests), shows the text and items gained");
        w.WriteLine("  quest boss --role R --kind island-war|goblin-king [--fight-action attack|skill:ID|item:ID|run] [--max-fight-rounds N] [--min-hp-percent N]");
        w.WriteLine("             [--execute --approval-token TOKEN]   start the boss (bigisland.php?action=bossfight | cobbsknob.php?action=throneroom) and fight it to the end");
        w.WriteLine("             goblin-king needs the Harem Girl Disguise or the Elite Guard Uniform worn (+ Knob Goblin Perfume); the preview checks that");
        w.WriteLine("  quest tiles --role R [--execute --approval-token TOKEN]   solve the Hidden Temple tile puzzle (BANANAS, bottom to top); stops at Squish! (exit 3)");
        w.WriteLine("      previews send nothing (goblin-king reads the status); exit 0 ok, 2 usage, 3 refused/lost/Squish, 4 fight or choice open / unclear");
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

    /// <summary>"You acquire an item: &lt;b&gt;X&lt;/b&gt;" and "...&lt;b&gt;X&lt;/b&gt; (3)" of a page, effects apart.</summary>
    internal static (object[] Items, string[] Effects) AcquiredOnPage(string html)
    {
        var items = new List<object>();
        var effects = new List<string>();
        foreach (Match m in AcquireItem.Matches(html))
        {
            var name = System.Net.WebUtility.HtmlDecode(m.Groups["name"].Value).Trim();
            if (m.Groups["kind"].Value.Contains("effect", StringComparison.OrdinalIgnoreCase)) { effects.Add(name); continue; }
            var qty = m.Groups["qty"].Success && int.TryParse(m.Groups["qty"].Value.Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var q) ? q
                : Regex.Match(m.Groups["kind"].Value, @"^(\d[\d,]*)").Success
                    && int.TryParse(Regex.Match(m.Groups["kind"].Value, @"^(\d[\d,]*)").Groups[1].Value.Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;
            items.Add(new { name, quantity = qty });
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

    /// <summary>Which throne-room outfit is worn (by item ids), and whether the perfume effect is active. Pure.</summary>
    internal static object GoblinKingPrerequisites(IEnumerable<int> wornItemIds, IEnumerable<ActiveEffect> effects, out bool outfitWorn)
    {
        var worn = wornItemIds.ToHashSet();
        var outfit = KingOutfits.FirstOrDefault(o => o.Parts.All(worn.Contains)).Name;
        var perfume = effects.Any(e => e.Id == KnobGoblinPerfumeEffect || e.Name.Contains("Knob Goblin Perfume", StringComparison.OrdinalIgnoreCase));
        var warnings = new List<string>();
        if (outfit is null) warnings.Add("Neither the Knob Goblin Harem Girl Disguise (veil + pants) nor the Knob Goblin Elite Guard Uniform (helm, polearm, pants) is worn.");
        else if (outfit.Contains("Harem", StringComparison.Ordinal) && !perfume) warnings.Add("The Harem Girl Disguise needs the Knob Goblin Perfume effect, which is not active.");
        else if (outfit.Contains("Elite", StringComparison.Ordinal) && !perfume) warnings.Add("The Elite Guard Uniform is worn; KoLibri cannot verify the cake/perfume requirement.");
        outfitWorn = outfit is not null;
        return new { outfit, perfumeActive = perfume, warnings = warnings.ToArray(), ready = outfit is not null && warnings.Count == 0 };
    }

    private static async Task<int> QuestBossAsync(string[] args)
    {
        StrictOptions.Only(args, ["--role", "--kind", "--approval-token", "--fight-action", "--max-fight-rounds", "--min-hp-percent"], ["--execute"]);
        var role = StrictOptions.Role(args);
        var kind = (StrictOptions.Value(args, "--kind") ?? throw new ArgumentException("quest boss requires --kind island-war|goblin-king.")).ToLowerInvariant();
        if (kind is not ("island-war" or "goblin-king"))
            throw new ArgumentException($"--kind '{kind}' is not island-war or goblin-king.");
        var actionText = StrictOptions.Value(args, "--fight-action") ?? DefaultFightAction;
        var action = ParseFightAction(actionText);
        var maxRounds = StrictOptions.Int(args, "--max-fight-rounds", DefaultMaxFightRounds, 1, int.MaxValue);
        var minHp = StrictOptions.Int(args, "--min-hp-percent", DefaultMinHpPercent, 0, 100);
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
                requests = new[] { request }, fightAction = actionText, maxFightRounds = maxRounds, minHpPercent = minHp, prerequisites,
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
                    message = "The throne room needs the Harem Girl Disguise or the Elite Guard Uniform worn. Nothing was sent. Wear one (`outfit --wear ...`) and try again."
                });
                return 3;
            }
        }

        var page = kind == "island-war"
            ? await QuestGetAsync(session2, "bigisland.php", new Dictionary<string, string> { ["action"] = "bossfight" })
            : await QuestGetAsync(session2, "cobbsknob.php", new Dictionary<string, string> { ["action"] = "throneroom" });
        var (items, effects) = AcquiredOnPage(page.Html);
        var outcome = FinishedFightOutcome(page.Html);
        FightResult? fought = null;
        OpenState? open = null;
        var strategy = new CliCombatStrategy(action, minHp);
        if (outcome is null)
        {
            open = await DetectOpenAsync(session2);
            if (open.Kind == "Fight")
            {
                fought = await session2.Adventure.FightToEndAsync(strategy, maxRounds, CancellationToken.None);
                outcome = fought.Outcome switch
                {
                    FightOutcome.Won => "Won",
                    FightOutcome.Lost => "Lost",
                    FightOutcome.RanAway => "RanAway",
                    FightOutcome.Stopped => "Open",
                    _ => "Unknown"
                };
                if (outcome is "Won" or "Lost" or "RanAway") open = await OpenAfterFightAsync(session2);
            }
            else if (open.Kind == "Choice") outcome = "OpenChoice";
            else if (open.IsUnavailable) outcome = "Unknown";
            else outcome = LooksLikeFightPage(page.Html) ? "Ended" : "NoFight";
        }

        var stillOpenFight = outcome == "Open";
        var choice = outcome is "OpenChoice" || (open is { Kind: "Choice" } && outcome is "Won") ? open : null;
        var stopReason = outcome == "Open" ? strategy.StopReason ?? "FightRoundLimitReached" : null;
        WriteJson(new
        {
            command = "quest boss", readOnly = false, executed = true, role = role.ToString(), kind, request, outcome,
            message = outcome switch
            {
                "Won" => "The boss fight is won.",
                "Lost" => "The boss fight was lost.",
                "RanAway" => "The fight was left (run away).",
                "Open" => $"The fight is still open ({stopReason}); finish it with the next command.",
                "OpenChoice" => "A choice is open now.",
                "Ended" => "KoL shows no open fight and the page had no win/loss marker; check the status and inventory.",
                "NoFight" => "The request did not start a fight (no fight or choice is open).",
                _ => "The state could not be read; check with `adventure inspect`."
            },
            monster = fought?.MonsterName, stopReason, rounds = fought?.Rounds.Select(RoundDocument).ToArray(),
            acquired = items, effects, items = fought is null ? null : ItemsDocument(fought.Items), meat = fought?.Meat,
            prerequisites = checkedPrerequisites, openFight = stillOpenFight, openChoice = choice is null ? null : OpenChoiceDocument(choice, role),
            text = outcome is "Won" or "Lost" or "NoFight" or "Ended" ? PageText.Plain(page.Html, 800) : null,
            nextCommand = stillOpenFight ? FightCommand(role, actionText, true, maxRounds, minHp)
                : choice?.Choice is { } c ? NextCommandFor(c, role)
                : outcome is "Ended" or "Unknown" ? $"kolibri adventure inspect --role {RoleName(role)}" : null
        });
        return outcome switch { "Won" or "RanAway" => 0, "Lost" or "NoFight" => 3, _ => 4 };
    }

    private static async Task<(object Document, bool OutfitWorn)> CheckGoblinKingAsync(KolibriSession session)
    {
        var status = await session.Character.GetStatusAsync(refresh: true);
        var equipment = await session.Inventory.GetEquipmentAsync(refresh: false);
        var document = GoblinKingPrerequisites(equipment.Slots.Values.Where(i => i is not null).Select(i => i!.Value.Id), status.Effects, out var worn);
        return (document, worn);
    }

    /// <summary>KoL's end markers of a fight page (also the auto-attacked boss start); null when the page does not say.</summary>
    internal static string? FinishedFightOutcome(string html)
        => html.Contains("<!--WINWINWIN-->", StringComparison.OrdinalIgnoreCase) ? "Won"
            : html.Contains("<!--LOSELOSELOSE-->", StringComparison.OrdinalIgnoreCase) ? "Lost" : null;

    private static bool LooksLikeFightPage(string html)
        => html.Contains("monname", StringComparison.OrdinalIgnoreCase) || html.Contains("action=attack", StringComparison.OrdinalIgnoreCase);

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

    /// <summary>Reads 7x9 tiles; null when the page is not that board (or the active row is not exactly one row).</summary>
    internal static TileBoard? ParseTiles(string html)
    {
        var cells = TileCell.Matches(html);
        if (cells.Count != TilesRows * TilesColumns) return null;
        var rows = new char[TilesRows][];
        for (var r = 0; r < TilesRows; r++) rows[r] = new char[TilesColumns];
        var active = new HashSet<int>();
        for (var i = 0; i < cells.Count; i++)
        {
            var (row, column) = Math.DivRem(i, TilesColumns);
            rows[row][column] = cells[i].Groups["letter"].Value[0];
            if (cells[i].Groups["cls"].Value == "cell") active.Add(row);
        }
        return active.Count == 1 ? new TileBoard(rows, active.Single()) : null;
    }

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
            if (html.Contains("No Visible Means of Support", StringComparison.OrdinalIgnoreCase))
                return TilesResult(role, "Solved", "The puzzle is solved: choice 125 (No Visible Means of Support) is open.", clicks, html,
                    $"kolibri choice submit --role {RoleName(role)} --choice 125 --option 3 --execute --approval-token <token>", 0);
            if (html.Contains("Squish!", StringComparison.Ordinal))
                return TilesResult(role, "Squish", "Squish! A wrong tile was hit; stopped at once.", clicks, html, null, 3);
            var board = ParseTiles(html);
            if (board is null)
                return TilesResult(role, "Unparsed", "The page is not the 7x9 tile puzzle (or no single active row); nothing more was sent.", clicks, html,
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
