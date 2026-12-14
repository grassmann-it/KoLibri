using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KoLibri;
using KoLibri.Extras;

// `kolibri adventure run`: the live adventure loop, on KoLibri's Adventurer (RunAsync / FightToEndAsync / ChooseAsync).
// The other adventure subcommands of 0.4 were previews on the core kernel; they come back in a follow-up PR.
internal static partial class KolibriCli
{
    internal static Task<int> AdventureCommandAsync(string[] args) => AdventureCommandAsync(args, Environment.GetEnvironmentVariable);

    private static string AdventureRunMode(string command) => command.ToLowerInvariant() switch
    {
        "run" or "execute" or "start" or "begin" => "run",
        "bounded-preview" or "run-preview" => "preview",
        _ => ""
    };

    private static bool IsAdventureRun(string command) => AdventureRunMode(command).Length > 0;

    private static async Task<int> AdventureCommandAsync(string[] args, Func<string, string?> env, Func<int?>? checkAgent = null)
    {
        if (args.Length == 0 || HasFlag(args, "--help") || IsHelp(args[0]))
        {
            PrintAdventureHelp();
            return 0;
        }

        var mode = AdventureRunMode(args[0]);
        if (mode.Length > 0)
            return await AdventureRunAsync(args[1..], env, mode == "preview", checkAgent);

        return args[0].ToLowerInvariant() switch
        {
            "locations" or "location" or "list" => await AdventureLocationsAsync(args[1..]),
            "inspect" or "status" or "resume" => await AdventureInspectAsync(args[1..]),
            "step" or "advance" => await AdventureStepAsync(args[1..]),
            "fight" => await AdventureFightAsync(args[1..]),
            "stop" or "abort" or "choice-chain" or "choicechain" => AdventureRetiredCommand(args[0]),
            _ => Fail($"Unknown adventure command: {args[0]}")
        };
    }

    internal const string DefaultFightAction = "attack";
    internal const int DefaultMaxFightRounds = 30;
    internal const int DefaultMinHpPercent = 20;

    private static readonly Regex SnarfblatInId = new(@"(?:^|[=:])(\d+)(?:[:]|$)", RegexOptions.Compiled);

    /// <summary>"adventure=543:Name" → 543, "113" → 113 (as AdventureLocationIds in 0.4).</summary>
    internal static bool TryGetSnarfblat(string? locationId, out int snarfblat)
    {
        snarfblat = 0;
        if (string.IsNullOrWhiteSpace(locationId)) return false;
        var match = SnarfblatInId.Match(locationId.Trim());
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out snarfblat) && snarfblat > 0;
    }

    /// <summary>--fight-action → combat action: attack, run, skill:ID, item:ID.</summary>
    internal static CombatAction ParseFightAction(string text)
    {
        var value = text.Trim().ToLowerInvariant();
        if (value is "attack") return CombatAction.Attack;
        if (value is "run" or "runaway") return CombatAction.RunAway;
        if (value.StartsWith("skill:", StringComparison.Ordinal) && int.TryParse(value[6..], out var skill) && skill > 0) return CombatAction.Skill(skill);
        if (value.StartsWith("item:", StringComparison.Ordinal) && int.TryParse(value[5..], out var item) && item > 0) return CombatAction.Item(item);
        throw new ArgumentException($"--fight-action '{text}' is not one of attack, run, skill:ID, item:ID. Nothing was sent.");
    }

    /// <summary>The fight rule of 0.4: the first configured action every round, and the fight is handed back below the HP floor.</summary>
    internal sealed class CliCombatStrategy(CombatAction? action, int minHpPercent, ICombatStrategy? rules = null,
        bool stopOnTurtle = false) : ICombatStrategy
    {
        public string? StopReason { get; private set; }

        public CombatAction Next(CombatContext context)
        {
            StopReason = null;
            if (stopOnTurtle && context.IsTurtleMonster)
            {
                StopReason = "TurtleEncounter";
                return CombatAction.Stop;
            }
            if (minHpPercent > 0 && (context.MaxHp <= 0 || 100L * context.Hp < (long)minHpPercent * context.MaxHp))
            {
                StopReason = "HpBelowMinimum";
                return CombatAction.Stop;
            }
            if (rules is not null)
            {
                var next = rules.Next(context);
                if (next.Kind == CombatActionKind.Stop) StopReason = "UnknownFight";
                return next;
            }
            if (action is null)
            {
                StopReason = "UnknownFight";
                return CombatAction.Stop;
            }
            return action;
        }
    }

    // ---- farm flags (P2-W5): pure parsers, all refusals happen before a session is opened ----

    private static int ParseItemRef(string text, GameData data, string flag)
    {
        text = text.Trim();
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) return id;
        return data.FindItem(text)?.Item.Id
            ?? throw new ArgumentException($"{flag}: unknown item '{text}' (use an item id or the exact item name). Nothing was sent.");
    }

    private static int ParseSkillRef(string text, GameData data, string flag)
    {
        text = text.Trim();
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) return id;
        return data.FindSkill(text)?.Skill.Id
            ?? throw new ArgumentException($"{flag}: unknown skill '{text}' (use a skill id or the exact skill name). Nothing was sent.");
    }

    /// <summary>One STEP: rest | item:ID|NAME | skill:ID|NAME.</summary>
    internal static RecoveryStep ParseRecoveryStep(string text, GameData data, string flag)
    {
        text = text.Trim();
        if (text.Equals("rest", StringComparison.OrdinalIgnoreCase)) return RecoveryStep.Rest;
        if (text.StartsWith("item:", StringComparison.OrdinalIgnoreCase)) return RecoveryStep.UseItem(new ItemRef(ParseItemRef(text[5..], data, flag)));
        if (text.StartsWith("skill:", StringComparison.OrdinalIgnoreCase)) return RecoveryStep.Cast(new SkillRef(ParseSkillRef(text[6..], data, flag)));
        throw new ArgumentException($"{flag}: step '{text}' is not one of rest, item:ID|NAME, skill:ID|NAME. Nothing was sent.");
    }

    /// <summary>PCT:STEP[,STEP...] (--recover-hp / --recover-mp).</summary>
    internal static (int Percent, IReadOnlyList<RecoveryStep> Steps) ParseRecoverSpec(string text, GameData data, string flag)
    {
        var separator = text.IndexOf(':');
        if (separator <= 0 || separator == text.Length - 1
            || !int.TryParse(text[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var percent) || percent is < 1 or > 100)
            throw new ArgumentException($"{flag} expects PCT:STEP[,STEP...] with PCT 1-100 (STEP = rest | item:ID|NAME | skill:ID|NAME). Nothing was sent.");
        var steps = text[(separator + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(step => ParseRecoveryStep(step, data, flag)).ToList();
        if (steps.Count == 0) throw new ArgumentException($"{flag} needs at least one step. Nothing was sent.");
        return (percent, steps);
    }

    /// <summary>EFFECT:MINTURNS:STEP (--upkeep). The effect is an id: the library has no public effect-name lookup yet.</summary>
    internal static IRecoveryPolicy ParseUpkeep(string text, GameData data)
    {
        var parts = text.Split(':', 3);
        if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var effect) || effect <= 0
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minTurns) || minTurns < 1)
            throw new ArgumentException("--upkeep expects EFFECT_ID:MINTURNS:STEP (STEP = rest | item:ID|NAME | skill:ID|NAME). Nothing was sent.");
        var step = ParseRecoveryStep(parts[2], data, "--upkeep");
        if (step.Kind is not (RecoveryStepKind.Rest or RecoveryStepKind.UseItem or RecoveryStepKind.Cast))
            throw new ArgumentException("--upkeep: the step must be rest, item or skill. Nothing was sent.");
        return RecoveryPolicies.Upkeep(effect, minTurns, step);
    }

    /// <summary>The combined recovery policy of --recover-hp, --recover-mp and every --upkeep (none if no flag is given).</summary>
    internal static IRecoveryPolicy BuildRecovery(string[] args, GameData data)
    {
        var policies = new List<IRecoveryPolicy>();
        var hp = StrictOptions.Value(args, "--recover-hp") is { } hpText ? ParseRecoverSpec(hpText, data, "--recover-hp") : (0, (IReadOnlyList<RecoveryStep>)Array.Empty<RecoveryStep>());
        var mp = StrictOptions.Value(args, "--recover-mp") is { } mpText ? ParseRecoverSpec(mpText, data, "--recover-mp") : (0, (IReadOnlyList<RecoveryStep>)Array.Empty<RecoveryStep>());
        foreach (var upkeep in GetOptions(args, "--upkeep")) policies.Add(ParseUpkeep(upkeep, data));
        if (hp.Item1 > 0 || mp.Item1 > 0) policies.Insert(0, RecoveryPolicies.Simple(hp.Item1, mp.Item1, hp.Item2, mp.Item2));
        return policies.Count == 0 ? RecoveryPolicies.None : policies.Count == 1 ? policies[0] : RecoveryPolicies.Combine(policies.ToArray());
    }

    /// <summary>--stop-item ID|NAME:N, --stop-when-item-stalls ID|NAME:N, --stall-turns N, --stop-monster NAME, --stop-title REGEX, --stop-on-turtle.</summary>
    internal static IReadOnlyList<StopCondition> BuildFarmStops(string[] args, GameData data, IEnumerable<StopCondition>? fileConditions = null)
    {
        var result = new List<StopCondition>();
        foreach (var text in GetOptions(args, "--stop-item"))
        {
            var separator = text.LastIndexOf(':');
            if (separator <= 0 || !int.TryParse(text[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1)
                throw new ArgumentException("--stop-item expects ID|NAME:COUNT (for example knucklebone:200). Nothing was sent.");
            result.Add(StopCondition.ItemCountAtLeast(new ItemRef(ParseItemRef(text[..separator], data, "--stop-item")), count));
        }
        foreach (var text in GetOptions(args, "--stop-when-item-stalls"))
        {
            var separator = text.LastIndexOf(':');
            if (separator <= 0 || !int.TryParse(text[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var turns) || turns < 1)
                throw new ArgumentException("--stop-when-item-stalls expects ID|NAME:TURNS with TURNS >= 1 (for example 12051:15). Nothing was sent.");
            result.Add(StopCondition.ItemStalled(new ItemRef(ParseItemRef(text[..separator], data, "--stop-when-item-stalls")), turns));
        }
        if (StrictOptions.Value(args, "--stall-turns") is { } stallText)
        {
            if (!int.TryParse(stallText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var stallTurns) || stallTurns < 1)
                throw new ArgumentException("--stall-turns expects a whole number >= 1. Nothing was sent.");
            var itemTargets = result.Concat(fileConditions ?? Array.Empty<StopCondition>())
                .Where(c => c.Kind == StopConditionKind.ItemCountAtLeast && c.Id is > 0)
                .Select(c => c.Id!.Value)
                .Distinct()
                .ToArray();
            if (itemTargets.Length == 0)
                throw new ArgumentException("--stall-turns requires at least one --stop-item (or use --stop-when-item-stalls ITEM:N). Nothing was sent.");
            var alreadyStalled = result.Where(c => c.Kind == StopConditionKind.ItemStalled && c.Id is > 0).Select(c => c.Id!.Value).ToHashSet();
            foreach (var itemId in itemTargets)
                if (!alreadyStalled.Contains(itemId))
                    result.Add(StopCondition.ItemStalled(new ItemRef(itemId), stallTurns));
        }
        foreach (var name in GetOptions(args, "--stop-monster"))
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("--stop-monster needs a monster name. Nothing was sent.");
            result.Add(StopCondition.MonsterSeen(name));
        }
        foreach (var regex in GetOptions(args, "--stop-title"))
        {
            try { result.Add(StopCondition.EncounterTitle(regex)); }
            catch (ArgumentException exception) { throw new ArgumentException($"--stop-title '{regex}' is not a valid pattern: {exception.Message} Nothing was sent."); }
        }
        if (HasFlag(args, "--stop-on-turtle")) result.Add(StopCondition.TurtleEncounter());
        return result;
    }

    /// <summary>--combat-rules TEXT or --combat-rules-file PATH (exclusive with --fight-action); null if neither is given.</summary>
    internal static ICombatStrategy? BuildRulesStrategy(string[] args, GameData data)
    {
        var text = StrictOptions.Value(args, "--combat-rules");
        var path = StrictOptions.Value(args, "--combat-rules-file");
        if (text is null && path is null) return null;
        if (text is not null && path is not null) throw new ArgumentException("Pass either --combat-rules or --combat-rules-file, not both. Nothing was sent.");
        if (StrictOptions.Value(args, "--fight-action") is not null || HasFlag(args, "--no-auto-fight"))
            throw new ArgumentException("--combat-rules / --combat-rules-file exclude --fight-action and --no-auto-fight. Nothing was sent.");
        if (path is not null)
        {
            if (!File.Exists(path)) throw new ArgumentException($"Combat rules file '{path}' was not found. Nothing was sent.");
            text = File.ReadAllText(path);
        }
        try { return CombatStrategies.FromRules(text!, data); }
        catch (ArgumentException exception)
        {
            var flag = path is null ? "--combat-rules" : "--combat-rules-file";
            throw new ArgumentException($"{flag}: {exception.Message} Nothing was sent.", exception);
        }
    }

    /// <summary>The stop conditions the run used (--conditions-file, --stop-item, --stop-when-item-stalls, --stall-turns, --stop-monster, --stop-title, --stop-on-turtle).</summary>
    internal static object[] ConditionsDocument(IEnumerable<StopCondition> conditions, GameData data)
        => conditions.Select(c => c.Kind switch
        {
            StopConditionKind.ItemCountAtLeast => (object)new { kind = c.Kind.ToString(), itemId = c.Id, item = c.Id is { } id ? data.Item(new ItemRef(id))?.Name : null, count = c.Value },
            StopConditionKind.ItemStalled => new { kind = c.Kind.ToString(), itemId = c.Id, item = c.Id is { } id ? data.Item(new ItemRef(id))?.Name : null, stallTurns = c.Value },
            StopConditionKind.MonsterSeen => new { kind = c.Kind.ToString(), monster = c.Pattern },
            StopConditionKind.EncounterTitle => new { kind = c.Kind.ToString(), pattern = c.Pattern },
            StopConditionKind.EffectMissing => new { kind = c.Kind.ToString(), effectId = c.Id },
            StopConditionKind.HpBelowPercent or StopConditionKind.MpBelowPercent => new { kind = c.Kind.ToString(), percent = c.Value },
            StopConditionKind.TurtleEncounter => new { kind = c.Kind.ToString() },
            _ => new { kind = c.Kind.ToString(), value = c.Value }
        }).ToArray();

    /// <summary>The recovery policy of the run (--recover-hp, --recover-mp, --upkeep); null when none is set.</summary>
    internal static object? RecoveryPolicyDocument(string[] args, GameData data)
    {
        var hp = GetOption(args, "--recover-hp");
        var mp = GetOption(args, "--recover-mp");
        var upkeep = GetOptions(args, "--upkeep").ToArray();
        if (hp is null && mp is null && upkeep.Length == 0) return null;
        object? Spec(string? text, string flag)
        {
            if (text is null) return null;
            var (percent, steps) = ParseRecoverSpec(text, data, flag);
            return new { belowPercent = percent, steps = RecoveryDocument(steps) };
        }
        return new { hp = Spec(hp, "--recover-hp"), mp = Spec(mp, "--recover-mp"), upkeep };
    }

    private static object[] RecoveryDocument(IReadOnlyList<RecoveryStep> steps)
        => steps.Select(step => (object)new { kind = step.Kind.ToString(), id = step.Id > 0 ? step.Id : (int?)null, times = step.Times > 1 ? step.Times : (int?)null, reason = step.Reason }).ToArray();

    /// <summary>Asks the first resolver; if it has no option, the second one decides (policy file first, built-in table second). A single-option leave choice still falls through even when another option was configured for the same choice ID.</summary>
    internal sealed class FirstAnswerResolver(IChoiceResolver first, IChoiceResolver second, IReadOnlyDictionary<int, int> configured) : IChoiceResolver
    {
        public ChoiceDecision Resolve(ChoiceContext context)
        {
            var decision = first.Resolve(context);
            if (decision.Option is not null) return decision;
            return !configured.ContainsKey(context.ChoiceId) || ChoiceDefaults.IsSingleLeaveChoice(context)
                ? second.Resolve(context)
                : decision;
        }
    }

    /// <summary>Records every automatic choice, like the 0.4 resolver log (autoChoices).</summary>
    internal sealed class LoggingChoiceResolver(IChoiceResolver inner, string location) : IChoiceResolver
    {
        public List<object> Log { get; } = new();

        public ChoiceDecision Resolve(ChoiceContext context)
        {
            var decision = inner.Resolve(context);
            if (decision.Option is { } option)
                Log.Add(new { adventureId = location, choiceId = context.ChoiceId.ToString(CultureInfo.InvariantCulture), title = context.Title, option,
                    source = decision.Source.ToString(), reason = decision.Reason });
            return decision;
        }
    }

    /// <summary>The 0.4 condition file (AdventureCondition JSON) as stop conditions; unsupported kinds stop before anything is sent.</summary>
    internal static IReadOnlyList<StopCondition> ReadStopConditions(JsonElement[] conditions)
    {
        var result = new List<StopCondition>();
        foreach (var c in conditions)
        {
            string Text(string name)
            {
                if (c.ValueKind != JsonValueKind.Object) return "";
                foreach (var p in c.EnumerateObject())
                    if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                        return p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetRawText() : p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : "";
                return "";
            }
            var kind = Text("kind").ToLowerInvariant();
            var op = Text("operator").ToLowerInvariant();
            if (!int.TryParse(Text("target"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var target) || target < 0)
                throw new ArgumentException($"--conditions-file needs a non-negative whole-number target: {c.GetRawText()}.");
            var key = Text("key");
            if (kind is "itemcount" && op is "" or "atleast" && int.TryParse(key, out var item) && item > 0)
                result.Add(StopCondition.ItemCountAtLeast(item, target));
            else if (kind is "itemstalled" && op is "" or "atleast" or "turns" && int.TryParse(key, out var stalledItem) && stalledItem > 0 && target >= 1)
                result.Add(StopCondition.ItemStalled(stalledItem, target));
            else if (kind is "adventuresremaining" or "turnsremaining" && op is "atmost")
                result.Add(StopCondition.AdventuresAtMost(target));
            else
                throw new ArgumentException($"Condition {c.GetRawText()} is not supported in KoLibri 0.5 (supported: ItemCount AtLeast with an item id, ItemStalled with an item id and target >= 1, AdventuresRemaining AtMost). Nothing was sent.");
        }
        return result;
    }

    /// <summary>
    /// Normalizes <c>--mood NAME</c> to <c>--mood-profile NAME</c> only when NAME does not start with '-' and the
    /// location is given via <c>--location</c> or <c>--adventure</c>; otherwise throws <see cref="ArgumentException"/>
    /// on ambiguous positional arguments before any network call.
    /// </summary>
    internal static string[] NormalizeMoodArgs(string[] args)
    {
        var hasExplicitLocation = args.Any(a =>
            string.Equals(a, "--location", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "--adventure", StringComparison.OrdinalIgnoreCase));
        var result = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--mood", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    if (!hasExplicitLocation)
                        throw new ArgumentException(
                            $"Ambiguous '--mood {args[i + 1]}': pass --location LOCATION or use --mood-profile NAME instead. Nothing was sent.");
                    result.Add("--mood-profile");
                    result.Add(args[++i]);
                    continue;
                }
            }
            result.Add(args[i]);
        }
        return result.ToArray();
    }

    private static async Task<int> AdventureRunAsync(string[] args, Func<string, string?> env, bool previewAlias, Func<int?>? checkAgent)
    {
        args = NormalizeMoodArgs(args);
        var execute = HasFlag(args, "--execute");
        if (previewAlias && execute)
            throw new ArgumentException("Adventure preview aliases do not accept --execute. Use 'adventure run' to execute.");
        var positional = StrictOptions.Only(args,
            [.. ContinueValueOptions, "--location", "--adventure", "--snarfblat", "--role", "--run-id",
                "--approval-token", "--fight-action", "--choice-action", "--upkeep", "--stop-item", "--stop-when-item-stalls", "--stop-monster", "--stop-title"],
            ["--execute", "--no-auto-fight", "--stop-on-turtle", "--no-choice-defaults", "--mood"], allowPositional: true);
        var hasMoodFlag = HasFlag(args, "--mood");
        var moodProfileOption = StrictOptions.Value(args, "--mood-profile");
        if (hasMoodFlag && moodProfileOption is not null)
            throw new ArgumentException("Pass either --mood or --mood-profile, not both. Nothing was sent.");
        var moodProfileName = moodProfileOption ?? (hasMoodFlag ? MoodStore.DefaultProfileName : null);
        if (moodProfileName is not null)
            MoodStore.ValidateIdentifier(moodProfileName, "--mood-profile");

        var locationArg = StrictOptions.Value(args, "--location");
        var adventureArg = StrictOptions.Value(args, "--adventure");
        if (new[] { locationArg, adventureArg, positional }.Count(value => value is not null) > 1)
            throw new ArgumentException("Specify the adventure location once.");
        var location = locationArg ?? adventureArg ?? positional ?? throw new ArgumentException("--location LOCATION is required.");
        var runId = StrictOptions.Value(args, "--run-id") ?? $"cli-{Guid.NewGuid():N}";
        var role = StrictOptions.Role(args);
        // An explicit --snarfblat wins; otherwise a catalog id ("adventure=543:Name") supplies it.
        var snarfblat = StrictOptions.Int(args, "--snarfblat", TryGetSnarfblat(location, out var catalogSnarfblat) ? catalogSnarfblat : 0, 1, int.MaxValue);
        if (snarfblat == 0)
            throw new ArgumentException($"No location number (snarfblat) for '{location}'. Pass --snarfblat N. Nothing was sent.");

        var turnsWanted = StrictOptions.Int(args, "--max-turns", StrictOptions.Int(args, "--turns", 1, 1, int.MaxValue), 1, int.MaxValue);
        if (HasFlag(args, "--max-turns") && HasFlag(args, "--turns"))
            throw new ArgumentException("Pass either --max-turns or --turns, not both.");
        var loopDeadline = TimeSpan.FromSeconds(StrictOptions.Int(args, "--max-duration-seconds", 300 * Math.Min(turnsWanted, 100), 1, int.MaxValue));
        var minHpPercent = StrictOptions.Int(args, "--min-hp-percent", DefaultMinHpPercent, 0, 100);
        var maxFightRounds = StrictOptions.Int(args, "--max-fight-rounds", DefaultMaxFightRounds, 1, int.MaxValue);
        var maxRecoveryAdventures = StrictOptions.Int(args, "--max-recovery-adventures", 0, 0, int.MaxValue);
        var approvalToken = StrictOptions.Value(args, "--approval-token");
        var fightActionText = StrictOptions.Value(args, "--fight-action");
        var conditionsPath = StrictOptions.Value(args, "--conditions-file");
        var conditions = conditionsPath is null ? Array.Empty<JsonElement>() : ReadJsonArray<JsonElement>(conditionsPath, "conditions");

        await using var client = CreateClient(env);
        var data = client.Data;
        var fileStops = ReadStopConditions(conditions);
        var stopWhen = fileStops.Concat(BuildFarmStops(args, data, fileStops)).ToArray();
        var recovery = BuildRecovery(args, data);
        MoodProfile? moodProfile = null;
        var maxRecoveryStepsPerTurn = 5;
        if (moodProfileName is not null)
        {
            var moodStore = MoodStore.ForAccount(client.Options.StateDirectory ?? MoodStore.DefaultRoot(), AccountIdOf(role));
            moodProfile = moodStore.GetProfile(moodProfileName);
            var moodPolicy = MoodCompiler.ToRecoveryPolicy(moodProfile, data);
            if (!ReferenceEquals(moodPolicy, RecoveryPolicies.None))
                recovery = ReferenceEquals(recovery, RecoveryPolicies.None)
                    ? moodPolicy
                    : RecoveryPolicies.Combine(recovery, moodPolicy);
            maxRecoveryStepsPerTurn = Math.Max(5, MoodCompiler.StepsPerTurn(moodProfile));
        }
        var moodDocument = moodProfile is null
            ? null
            : new { profile = moodProfile.Name, entries = MoodEntriesDocument(moodProfile.Entries) };
        var rules = BuildRulesStrategy(args, data);
        var stopOnTurtle = HasFlag(args, "--stop-on-turtle");
        var useChoiceDefaults = !HasFlag(args, "--no-choice-defaults");
        var fightAction = fightActionText is not null ? ParseFightAction(fightActionText)
            : rules is null && !HasFlag(args, "--no-auto-fight") ? CombatAction.Attack : null;
        var choiceTable = new Dictionary<int, int>();
        foreach (var choice in GetOptions(args, "--choice-action"))
        {
            var separator = choice.IndexOf(':');
            if (separator <= 0 || !int.TryParse(choice[..separator], out var choiceId) || choiceId <= 0
                || !int.TryParse(choice[(separator + 1)..], out var optionId) || optionId <= 0)
                throw new ArgumentException("--choice-action expects CHOICE_ID:OPTION_ID (positive integers).");
            choiceTable[choiceId] = optionId;
        }

        if (!execute)
        {
            WriteJson(new
            {
                command = "adventure run",
                readOnly = true,
                previewOnly = true,
                executed = false,
                approvalRequired = true,
                runId,
                location,
                snarfblat,
                role = role.ToString(),
                mood = moodDocument,
                conditions,
                note = "Preview only. Add --execute and --approval-token to submit allowlisted requests."
            });
            return 0;
        }

        if (approvalToken is null)
            throw new ArgumentException("Live adventure execution requires --approval-token.");
        if (checkAgent?.Invoke() is { } blocked) return blocked;
        if (!await AgentGuard.ApprovalTokenValidAsync(approvalToken).ConfigureAwait(false))
            throw new ArgumentException("The supplied approval token does not match the stored approval token. Nothing was sent.");

        var loopStarted = DateTimeOffset.UtcNow;
        var recoveryAdventures = 0;
        var itemStallConditions = stopWhen.Where(c => c.Kind == StopConditionKind.ItemStalled && c.Id is > 0 && c.Value >= 1).ToArray();
        var perTurnBaseStops = stopWhen.Where(c => c.Kind != StopConditionKind.ItemStalled).ToArray();
        StopCondition[] runStops = minHpPercent > 0 ? [.. perTurnBaseStops, StopCondition.HpBelowPercent(minHpPercent)] : perTurnBaseStops;
        // The 0.4 policy file keeps its per-choice defaults; the built-in table (ChoiceDefaults) is the fallback for choices it does not know.
        var config = ChoicePolicyStore(env, client.Options.StateDirectory).Load();
        var configured = MergeChoiceOptions(config, choiceTable);
        var policyResolver = config.Mode == ChoiceResolutionMode.AutoSafe ? ChoiceResolvers.Safe(configured) : ChoiceResolvers.FromTable(configured);
        var resolver = new LoggingChoiceResolver(useChoiceDefaults
            ? new FirstAnswerResolver(policyResolver, ChoiceDefaults.Resolver(stopOnTurtle: stopOnTurtle), configured)
            : policyResolver, location);

        KolibriSession session;
        try { session = await client.OpenAsync(AccountIdOf(role)); }
        catch (KolibriException exception) when (exception is not SessionExpiredException && exception.Message.StartsWith("No stored account", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{role} is not logged in. Run 'login --role {role.ToString().ToLowerInvariant()}'.");
        }
        await using var __ = session;
        // Request trail and the pages seen, for the unknown-page archive (0.4 #72/#73).
        var trail = new List<string>();
        session.Events.Request += (_, e) =>
        {
            trail.Add($"{e.Method.ToString().ToUpperInvariant()} {e.Path} -> {e.StatusCode} {e.Kind}");
            if (trail.Count > 20) trail.RemoveAt(0);
        };
        var pages = new List<Page>();
        session.Events.Encounter += (_, e) => { pages.Add(e.Encounter.Page); if (pages.Count > 10) pages.RemoveAt(0); };
        string? unknownPagePath = null;
        var steps = new List<object>();
        var turns = new List<object>();
        var recoverySteps = new List<RecoveryStep>();
        string stopReason = "Complete";
        RunResult? result = null;
        string? loopStop = null;
        string? fightStop = null;
        var currentRunId = runId;
        var before = await session.Character.GetStatusAsync(refresh: true);
        var stallStates = itemStallConditions.Length > 0
            ? BuildCliStallStates(itemStallConditions, await session.Inventory.GetAsync(refresh: true))
            : Array.Empty<CliItemStallState>();
        // The budget is real turns (RunResult.TurnsSpent: the adventure counter minus recovery rests), not loop passes. A pass that
        // spent none (a free fight, a free turtle choice) is bounded on its own: MaxFreeRuns in a row.
        var turnsSpent = 0;
        var freeRuns = 0;
        string? noProgressDetail = null;
        string? stallDetail = null;
        for (var turn = 1; turnsSpent < turnsWanted; turn++)
        {
            if (turn > 1) currentRunId = $"{runId}-{turn}";
            var strategy = new CliCombatStrategy(fightAction, minHpPercent, rules, stopOnTurtle);
            result = await session.Adventure.RunAsync(new RunRequest(snarfblat, 1)
            {
                Combat = strategy,
                Choices = resolver,
                // Before the first turn the CLI uses the HP floor for combat only. Between turns it stops after recovery.
                StopWhen = turn == 1 ? perTurnBaseStops : runStops,
                MaxRoundsPerFight = maxFightRounds,
                Recovery = recovery,
                MaxRecoveryStepsPerTurn = maxRecoveryStepsPerTurn,
                MaxRecoveryAdventures = Math.Max(0, maxRecoveryAdventures - recoveryAdventures)
            });
            recoverySteps.AddRange(result.RecoverySteps);
            recoveryAdventures += result.RecoveryAdventuresSpent;
            turnsSpent += result.TurnsSpent;
            stopReason = StopReasonName(result, strategy);
            if (result.StopReason == RunStopReason.NeedsCombat) fightStop = stopReason;
            foreach (var encounter in result.Encounters)
            {
                string? archived = null;
                if (encounter is BlockedEncounter { Reason: BlockReason.UnknownPage } unknown)
                {
                    var index = pages.FindLastIndex(p => !ReferenceEquals(p, unknown.Page));
                    archived = UnknownPageArchive.TrySave(unknown.Title == "Unreadable fight page" ? "UnknownFight" : "UnknownEncounter",
                        unknown.Page.Html, DateTimeOffset.UtcNow, trail.ToArray(), index >= 0 ? pages[index].Html : null,
                        client.Options.StateDirectory);
                    unknownPagePath = archived ?? unknownPagePath;
                }
                steps.Add(StepDocument(encounter, archived));
            }
            var after = await session.Character.GetStatusAsync(refresh: true);
            // Idle = the adventure this run started (not an encounter it finished from before) was no fight and no choice, and the counter,
            // corrected for recovery rests, did not move at all (a risen counter is not idle).
            var counterUnchanged = before.Adventures - after.Adventures - result.RecoveryAdventuresSpent == 0;
            var startedChain = result.StartedAt is { } startedAt ? result.Encounters.Skip(startedAt) : Enumerable.Empty<Encounter>();
            var chainHadEncounter = startedChain.Any(e => e is FightEncounter or FinishedFightEncounter or ChoiceEncounter);
            if (result.StopReason == RunStopReason.TurnsDone && result.StartedAt is not null && counterUnchanged && !chainHadEncounter)
            {
                // adventure.php answered with a page but no turn was used and no fight/choice happened (for example a finished
                // battlefield): that is not "Complete". The loop stops here instead of repeating forever.
                stopReason = "NoProgress";
                noProgressDetail = NoProgressDetail(result);
            }
            if (result.StopReason == RunStopReason.TurnsDone && noProgressDetail is null && stallStates.Length > 0)
            {
                foreach (var state in stallStates)
                {
                    var gained = result.Items.Where(i => i.Item.Id == state.ItemId).Sum(i => i.Quantity);
                    if (state.RecordTurn(gained, result.TurnsSpent))
                    {
                        stopReason = "ItemStalled";
                        stallDetail = Adventurer.FormatItemStalledDetail(state.ItemId, state.Count, state.StalledTurns, state.Limit, data);
                        break;
                    }
                }
            }
            turns.Add(new
            {
                turn,
                runId = currentRunId,
                stopReason,
                monster = result.Encounters.Select(MonsterOf).LastOrDefault(m => m is not null),
                recovery = RecoveryDocument(result.RecoverySteps),
                recoveryAdventuresSpent = result.RecoveryAdventuresSpent,
                adventuresBefore = before.Adventures,
                adventuresAfter = after.Adventures,
                turnsSpent = result.TurnsSpent,
                hp = after.MaxHp > 0 ? $"{after.Hp}/{after.MaxHp}" : null
            });
            if (result.StopReason != RunStopReason.TurnsDone) break;
            if (noProgressDetail is not null) break;
            if (stallDetail is not null) break;
            if (result.TurnsSpent == 0 && result.StartedAt is not null && !chainHadEncounter)
            {
                // No turn counted, but also no fight or choice that could have been free: the counter rose (adventures gained, or
                // spent elsewhere at the same time) or was misread. Counting this as a free run could start many paid adventures.
                stopReason = "CounterNotMoving";
                loopStop = "The adventure counter did not go down although no fight or choice happened; stopping instead of guessing.";
                break;
            }
            if (turnsSpent >= turnsWanted) break;
            if (turn >= turnsWanted + MaxFreeRuns)
            {
                // Hard cap on adventure.php starts per call, independent of how turns were counted.
                stopReason = "RunLimit";
                loopStop = $"Started {turn} adventures for {turnsWanted} requested turns; stopping instead of looping.";
                break;
            }
            freeRuns = result.TurnsSpent == 0 ? freeRuns + 1 : 0;
            if (freeRuns >= MaxFreeRuns)
            {
                stopReason = "FreeEncounterLimit";
                loopStop = $"{MaxFreeRuns} encounters in a row without a turn (free fights or free turtle choices); stopping instead of looping.";
                break;
            }
            if (after.Adventures <= 0) { loopStop = "No adventures left."; break; }
            if (DateTimeOffset.UtcNow - loopStarted >= loopDeadline)
            {
                stopReason = "DeadlineReached";
                loopStop = "The run's time limit was reached.";
                break;
            }
            before = after;
        }

        var needs = result?.StopReason == RunStopReason.NeedsChoice && result.Open is ChoiceEncounter open ? open : null;
        object? leftover = null;
        var leftoverFight = false;
        if (needs is null && result?.StopReason is not (RunStopReason.TurnsDone or RunStopReason.NeedsCombat))
        {
            var state = await DetectOpenAsync(session);
            leftoverFight = state.Kind == "Fight";
            leftover = state.IsUnavailable ? new { open = (bool?)null, message = state.Message } : state.IsOpen ? OpenChoiceDocument(state, role) : null;
        }
        var continueCommand = BuildContinueCommand(args, location, role, snarfblat);
        var fightOpen = needs is null ? FightStopDocument(fightStop ?? stopReason, fightStop is not null || leftoverFight, args, location, role, snarfblat) : null;
        WriteJson(new
        {
            command = "adventure run",
            readOnly = false,
            previewOnly = false,
            executed = true,
            approvalRequired = true,
            runId,
            location,
            role = role.ToString(),
            turnsRequested = turnsWanted,
            turnsDone = turnsSpent,
            recoverySteps = RecoveryDocument(recoverySteps),
            recoveryAdventuresSpent = recoveryAdventures,
            maxRecoveryAdventures,
            loopStop,
            stopReason,
            needsDecision = needs is null ? null : NeedsDecisionDocument(needs, runId, location, role, result!.Detail, continueCommand),
            openChoice = leftover,
            openFight = fightOpen,
            autoChoices = resolver.Log,
            conditions = ConditionsDocument(stopWhen, data),
            recoveryPolicy = RecoveryPolicyDocument(args, data),
            mood = moodDocument,
            turns,
            steps = steps.ToArray(),
            detail = stallDetail ?? noProgressDetail ?? result?.Detail,
            unknownPagePath,
            auditPath = (string?)null
        });
        if (needs is not null || leftover is not null || fightOpen is not null) return 4; // a choice or fight is open: needs the user, not an error
        if (noProgressDetail is not null) return 4; // idle: KoL gave a page but no turn; the script must not keep looping
        return stopReason is "GatewayStopped" or "FreeEncounterLimit" or "DeadlineReached" or "CounterNotMoving" or "RunLimit" ? 3 : 0;
    }

    private const int MaxFreeRuns = 10;

    /// <summary>A turtle choice (title pattern or marked in the choice table): free for Turtle Tamers, clicked through by default.</summary>
    internal static bool IsTurtleChoice(ChoiceEncounter choice)
        => Encounters.IsTurtleEncounter(choice) || (ChoiceDefaults.Embedded.TryGet(choice.ChoiceId, out var entry) && entry.Turtle);

    /// <summary>Why a run is called idle: the page KoL answered with, in a few words.</summary>
    private static string NoProgressDetail(RunResult result)
    {
        var last = result.Encounters.LastOrDefault();
        var title = (last?.Title is { Length: > 0 } t ? PageText.Redact(t) : PageText.Title(last?.Page.Html)) is { Length: > 0 } name ? $"'{name}'" : "an untitled page";
        var snippet = last is null ? "" : PageText.Plain(last.Page.Html, 160);
        return $"adventure.php answered with {title} but no turn was used (the adventure counter did not change) and no fight or choice happened"
            + (snippet.Length > 0 ? $": {snippet}" : ".")
            + " The location is probably finished or unavailable; the run stopped instead of repeating it.";
    }

    /// <summary>The 0.4 stop reason names (BoundedAdventureRunStopReason) for a 0.5 run result.</summary>
    private static string StopReasonName(RunResult result, CliCombatStrategy strategy) => result.StopReason switch
    {
        RunStopReason.TurnsDone => "Complete",
        RunStopReason.Condition => ConditionName(result.Detail),
        RunStopReason.Recovery => "Recovery",
        RunStopReason.NeedsChoice => "NeedsDecision",
        RunStopReason.NeedsCombat => strategy.StopReason ?? "FightRoundLimitReached",
        RunStopReason.Cancelled => "DeadlineReached",
        _ => "GatewayStopped"
    };

    private sealed class CliItemStallState(int itemId, int limit, int initialCount)
    {
        public int ItemId { get; } = itemId;
        public int Limit { get; } = limit;
        public int Count { get; private set; } = initialCount;
        public int StalledTurns { get; private set; }

        public bool RecordTurn(int gained, int turnsSpent)
        {
            if (gained > 0)
            {
                Count += gained;
                StalledTurns = 0;
                return false;
            }
            if (turnsSpent > 0)
                StalledTurns += turnsSpent;
            return StalledTurns >= Limit;
        }
    }

    private static CliItemStallState[] BuildCliStallStates(StopCondition[] conditions, Inventory baseline)
        => conditions.Select(c => new CliItemStallState(c.Id!.Value, c.Value, baseline.Count(new ItemRef(c.Id!.Value)))).ToArray();

    /// <summary>The stop condition that ended the run, from the library's detail text.</summary>
    private static string ConditionName(string? detail) => detail switch
    {
        _ when detail?.StartsWith("Monster seen", StringComparison.Ordinal) == true => "MonsterSeen",
        _ when detail?.StartsWith("Turtle Tamer", StringComparison.Ordinal) == true => "TurtleEncounter",
        _ when detail?.StartsWith("Encounter '", StringComparison.Ordinal) == true => "EncounterTitle",
        _ when detail?.StartsWith("Item stalled", StringComparison.Ordinal) == true => "ItemStalled",
        _ => "ConditionsSatisfied"
    };

    private static object StepDocument(Encounter encounter, string? unknownPagePath)
    {
        var monster = MonsterOf(encounter);
        var kind = encounter switch
        {
            FightEncounter or FinishedFightEncounter => "Fight",
            ChoiceEncounter => "Choice",
            NonCombatEncounter => "NonCombat",
            BlockedEncounter b => "Blocked:" + b.Reason,
            _ => encounter.GetType().Name
        };
        return new
        {
            status = kind,
            requestId = (string?)null,
            responseHash = (string?)null,
            abortReason = encounter is BlockedEncounter blocked ? blocked.Reason.ToString() : null,
            messages = encounter.Title is { } title ? new[] { PageText.Redact(title) } : Array.Empty<string>(),
            requiresRefresh = false,
            complete = encounter is NonCombatEncounter or FinishedFightEncounter,
            monster,
            turtleMonster = IsTurtleMonster(monster) ? true : (bool?)null,
            unknownPagePath
        };
    }

    /// <summary>Monster of an open fight or of one KoL ended on the same page (auto-attack).</summary>
    internal static string? MonsterOf(Encounter encounter) => encounter switch
    {
        FightEncounter f => f.MonsterName,
        FinishedFightEncounter d => d.MonsterName,
        _ => null
    };

    private static readonly Regex TurtleMonster = new(@"\b(turtles?|tortoises?|terrapins?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A fight against a turtle monster (only a marker; taming is never automated).</summary>
    internal static bool IsTurtleMonster(string? monsterName) => !string.IsNullOrWhiteSpace(monsterName) && TurtleMonster.IsMatch(monsterName);

    internal static object NeedsDecisionDocument(ChoiceEncounter choice, string runId, string location, AccountRole role, string? reason, string? continueCommand = null)
        => new
        {
            status = "NeedsDecision",
            runId,
            role = role.ToString(),
            adventureId = location,
            choiceId = choice.ChoiceId.ToString(CultureInfo.InvariantCulture),
            title = choice.Title,
            text = PageText.Plain(choice.Page.Html),
            options = choice.Options.Select(o => new { number = o.Option, text = o.Text }).ToArray(),
            reason,
            instruction = "A choice adventure is open and needs the user's decision. Show the options to the user and ask which one to take; do not guess.",
            resumeCommand = $"kolibri choice submit --role {role.ToString().ToLowerInvariant()} --choice {choice.ChoiceId} --option <N> --execute --approval-token <token>",
            thenContinue = continueCommand
        };

    /// <summary>
    /// When a run stops while a fight is still open (no usable fight action, round limit, HP floor), say so
    /// and name the exact command that finishes it. Never a silent stop mid-fight.
    /// </summary>
    internal static object? FightStopDocument(string stopReason, bool leftoverFight, string[] args, string location, AccountRole role, int? snarfblat)
    {
        if (!(stopReason is "FightRoundLimitReached" or "HpBelowMinimum" or "UnknownFight" || leftoverFight))
            return null;

        var finish = string.Join(' ', new[]
        {
            "kolibri adventure run", "--location", Quote(location), "--role", role.ToString().ToLowerInvariant(),
            snarfblat is > 0 ? $"--snarfblat {snarfblat.Value}" : "",
            "--fight-action", DefaultFightAction, "--execute", "--approval-token", "<token>"
        }.Where(x => x.Length > 0));
        var why = stopReason switch
        {
            "FightRoundLimitReached" => "the fight round limit was reached",
            "HpBelowMinimum" => "HP is below the configured minimum (or unknown)",
            "UnknownFight" => "no fight action is configured for this fight (--no-auto-fight or a non-matching --fight-action)",
            "TurtleEncounter" => "--stop-on-turtle stopped before the first fight action",
            _ => "the run stopped before the fight ended"
        };
        return new
        {
            open = true,
            message = $"A fight is still open on the account: {why}. It was not abandoned; finish it before anything else.",
            finishCommand = finish,
            note = "Add --max-fight-rounds N / --min-hp-percent N to change the bounds; the default fight action is 'attack'."
        };
    }

    private static readonly string[] ContinueValueOptions =
    {
        "--combat-rules", "--combat-rules-file", "--recover-hp", "--recover-mp", "--max-fight-rounds", "--min-hp-percent", "--max-duration-seconds", "--max-turns", "--turns", "--conditions-file",
        "--max-recovery-adventures", "--mood-profile", "--stall-turns"
    };

    /// <summary>The command that continues this run later: same location, snarfblat, rules and limits.</summary>
    internal static string BuildContinueCommand(string[] args, string location, AccountRole role, int? snarfblat)
    {
        var parts = new List<string>
        {
            "kolibri adventure run", "--location", Quote(location), "--role", role.ToString().ToLowerInvariant()
        };
        if (snarfblat is > 0) parts.AddRange(new[] { "--snarfblat", snarfblat.Value.ToString(CultureInfo.InvariantCulture) });
        foreach (var action in GetOptions(args, "--fight-action")) parts.AddRange(new[] { "--fight-action", Quote(action) });
        foreach (var choice in GetOptions(args, "--choice-action")) parts.AddRange(new[] { "--choice-action", Quote(choice) });
        foreach (var name in new[] { "--upkeep", "--stop-item", "--stop-when-item-stalls", "--stop-monster", "--stop-title" })
            foreach (var value in GetOptions(args, name)) parts.AddRange(new[] { name, Quote(value) });
        foreach (var flag in new[] { "--no-auto-fight", "--stop-on-turtle", "--no-choice-defaults", "--mood" })
            if (HasFlag(args, flag)) parts.Add(flag);
        foreach (var name in ContinueValueOptions)
            if (GetOption(args, name) is { } value) parts.AddRange(new[] { name, Quote(value) });
        parts.AddRange(new[] { "--execute", "--approval-token", "<token>" });
        return string.Join(' ', parts);
    }

    private static string Quote(string value)
        => value.Length > 0 && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '=' or ',' or '/')
            ? value : "\"" + value.Replace("\"", "\\\"") + "\"";

    private static string ReadAdventureId(string[] args)
        => GetOption(args, "--location")
            ?? GetOption(args, "--adventure")
            ?? Positionals(args).FirstOrDefault()
            ?? throw new ArgumentException("--location LOCATION is required.");

    private static T[] ReadJsonArray<T>(string path, string propertyName)
    {
        if (!File.Exists(path))
            throw new ArgumentException($"JSON file '{path}' was not found.");
        JsonDocument document;
        try { document = JsonDocument.Parse(File.ReadAllText(path)); }
        catch (JsonException exception) { throw new ArgumentException($"JSON file '{path}' is invalid.", exception); }
        using (document)
        {
            var root = document.RootElement;
            var element = root.ValueKind == JsonValueKind.Array ? root
                : root.ValueKind == JsonValueKind.Object && root.TryGetProperty(propertyName, out var nested) ? nested : default;
            if (element.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"{path} must be a JSON array or an object with '{propertyName}'.");
            return element.Deserialize<T[]>(JsonOptions) ?? Array.Empty<T>();
        }
    }

    private static int ReadInt(string[] args, string name, int fallback)
        => int.TryParse(GetOption(args, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    private static int? ReadNullableInt(string[] args, string name)
        => int.TryParse(GetOption(args, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static IReadOnlyList<string> Positionals(string[] args)
    {
        var values = new List<string>();
        for (var index = 0; index < args.Length; index++)
        {
            var value = args[index];
            if (value.StartsWith("-", StringComparison.Ordinal))
            {
                if (index + 1 < args.Length && !args[index + 1].StartsWith("-", StringComparison.Ordinal)) index++;
                continue;
            }
            values.Add(value);
        }
        return values;
    }

    private static void PrintAdventureHelp()
    {
        Console.WriteLine("  adventure run --location ID [--snarfblat N] [--role main] [--max-turns N] [--execute --approval-token TOKEN]");
        Console.WriteLine("      fights: default action 'attack' (override with --fight-action attack|run|skill:ID|item:ID, disable with --no-auto-fight),");
        Console.WriteLine("      bounded by --max-fight-rounds N (30) and --min-hp-percent N (20); a fight left open is reported as openFight with the command to finish it");
        Console.WriteLine("      choices: --choice-action CHOICE:OPTION plus the defaults of `choice policy`; single-option leave choices (e.g. shrines 781/783/785/787 option 6 \"Step away...\") are clicked automatically and logged in autoChoices; other unknown choices stop with needsDecision (exit 4)");
        Console.WriteLine("      farm flags: --combat-rules \"TEXT\" | --combat-rules-file PATH (instead of --fight-action; --min-hp-percent still applies),");
        Console.WriteLine("      --recover-hp PCT:STEP[,STEP] --recover-mp PCT:STEP[,STEP] --upkeep EFFECT_ID:MINTURNS:STEP (repeatable); STEP = rest | item:ID|NAME | skill:ID|NAME,");
        Console.WriteLine("      --mood [PROFILE] | --mood-profile PROFILE (maintain a saved multi-effect mood profile between turns; --mood alone uses 'default'),");
        Console.WriteLine("      --max-recovery-adventures N (0): paid-rest budget on top of --max-turns. With no budget left, only rests shown as free are sent.");
        Console.WriteLine("      --stop-item ID|NAME:N [--stall-turns N] --stop-when-item-stalls ID|NAME:N --stop-monster NAME --stop-title REGEX (repeatable), --stop-on-turtle (Turtle Tamer encounters are clicked through by default),");
        Console.WriteLine("      --no-choice-defaults (built-in farm choices such as 1060 -> 2 are on by default)");
        Console.WriteLine("      a page that used no turn and showed no fight or choice stops the run with stopReason NoProgress (exit 4); free turtle choices (329, 942, ...) are clicked through and do not count as turns");
        Console.WriteLine("      farm recipe: kolibri adventure run --location 439 --max-turns 50 --combat-rules \"attack\" --recover-hp 40:rest --stop-item knucklebone:200 --execute --approval-token TOKEN");
        Console.WriteLine("  choice pending|submit|policy                         see `choice --help`");
        Console.WriteLine("      start|begin are aliases of `adventure run`; bounded-preview|run-preview only accept preview options");
        Console.WriteLine("  adventure inspect [--role main]                      the open fight/choice (read-only, exit 4 if one is open)");
        Console.WriteLine("  adventure step --location ID [--snarfblat N] --execute --approval-token TOKEN   exactly one adventure, nothing resolved (alias: advance)");
        Console.WriteLine("  adventure fight --action attack|run|skill:ID|item:ID[,ID2] [--until-end --max-rounds N --min-hp-percent N] --execute --approval-token TOKEN");
        Console.WriteLine("      one round, or with --until-end the same action until the fight ends or a bound is reached (exit 4 = fight still open)");
        Console.WriteLine("  adventure locations [--name TEXT] [--id N] [--limit N]   location catalog (no login, no request)");
        Console.WriteLine("  adventure stop|abort|choice-chain: gone (exit 2, the message names the replacement)");
    }
}
