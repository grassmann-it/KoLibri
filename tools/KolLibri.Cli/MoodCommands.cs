using System.Globalization;
using KoLibri;
using KoLibri.Extras;

internal static partial class KolibriCli
{
    private static async Task<int> MoodCommandAsync(string[] args, Func<string, string?> env)
    {
        if (args.Length == 0 || HasFlag(args, "--help") || IsHelp(args[0]))
        {
            PrintMoodHelp(Console.Out);
            return 0;
        }

        return args[0].ToLowerInvariant() switch
        {
            "list" => MoodList(args[1..], env),
            "add" => await MoodAddAsync(args[1..], env),
            "remove" or "rm" or "delete" => MoodRemove(args[1..], env),
            "clear" => MoodClear(args[1..], env),
            "apply" => await MoodApplyAsync(args[1..], env),
            _ => Fail($"Unknown mood command: {args[0]}")
        };
    }

    internal static void PrintMoodHelp(TextWriter w)
    {
        w.WriteLine("  mood list [--role main|mallbot] [--profile default]               show saved mood entries (offline)");
        w.WriteLine("  mood add [--role R] --effect ID|NAME [--min-turns 5] (--step \"skill:...|item:...\" | --action \"cast ...|use ...\") [--profile P]");
        w.WriteLine("  mood remove [--role R] --effect ID|NAME [--profile P]             remove one effect from a mood profile (offline)");
        w.WriteLine("  mood clear [--role R] [--profile P]                               clear all entries in a mood profile (offline)");
        w.WriteLine("  mood apply [--role R] [--profile P] [--max-steps 20] [--execute]  preview (read-only) or apply mood now");
    }

    private static string ResolveMoodStateRoot(Func<string, string?> env)
    {
        if (ConfiguredStateDirectory is { Length: > 0 } configured)
            return configured;
        return MoodStore.DefaultRoot();
    }

    private static KoLmafiaCatalog? LoadMoodCatalog()
    {
        var dir = OptionsOverride?.Invoke().DataDirectory
            ?? GuardedOptionsOverride?.Invoke(null).DataDirectory
            ?? BundledDataDirectory();
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return null;
        try { return new MafiaDataLoader().Load(dir); }
        catch { return null; }
    }

    private static MoodStore OpenMoodStore(AccountRole role, Func<string, string?> env)
        => MoodStore.ForAccount(ResolveMoodStateRoot(env), AccountIdOf(role));

    private static string ReadProfileName(string[] args)
    {
        var name = StrictOptions.Value(args, "--profile") ?? MoodStore.DefaultProfileName;
        MoodStore.ValidateIdentifier(name, "--profile");
        return name;
    }

    private static object[] MoodEntriesDocument(IReadOnlyList<MoodEntry> entries)
        => entries.Select(e => (object)new
        {
            effectId = e.EffectId,
            effectName = e.EffectName,
            minTurns = e.MinTurns,
            kind = e.Kind.ToString(),
            id = e.Id,
            times = e.Times
        }).ToArray();

    private static int MoodList(string[] args, Func<string, string?> env)
    {
        StrictOptions.Only(args, ["--role", "--profile"], Array.Empty<string>());
        var role = StrictOptions.Role(args);
        var profileName = ReadProfileName(args);
        var store = OpenMoodStore(role, env);
        var profile = store.GetProfile(profileName);
        WriteJson(new
        {
            command = "mood list",
            readOnly = true,
            role = role.ToString(),
            accountId = AccountIdOf(role),
            profile = profile.Name,
            filePath = store.FilePath,
            entries = MoodEntriesDocument(profile.Entries)
        });
        return 0;
    }

    private static async Task<int> MoodAddAsync(string[] args, Func<string, string?> env)
    {
        StrictOptions.Only(args, ["--role", "--profile", "--effect", "--min-turns", "--step", "--action"], Array.Empty<string>());
        var role = StrictOptions.Role(args);
        var profileName = ReadProfileName(args);
        var effectText = StrictOptions.Value(args, "--effect")
            ?? throw new ArgumentException("--effect ID_OR_NAME is required.");
        var minTurns = StrictOptions.Int(args, "--min-turns", 5, 1, 100_000);
        var stepText = StrictOptions.Value(args, "--step");
        var actionText = StrictOptions.Value(args, "--action");
        if (stepText is not null && actionText is not null)
            throw new ArgumentException("Pass either --step or --action, not both.");
        var rawStep = stepText ?? actionText
            ?? throw new ArgumentException("--step \"skill:...|item:...\" or --action \"cast ...|use ...\" is required.");

        var catalog = LoadMoodCatalog();
        await using var dataClient = CreateClient(env);
        var resolvedEffect = MoodParser.ResolveEffect(effectText, catalog);
        var resolvedStep = MoodParser.ParseStep(rawStep, catalog, dataClient.Data);

        var entry = new MoodEntry(
            resolvedEffect.Id,
            resolvedEffect.Name,
            minTurns,
            resolvedStep.Kind,
            resolvedStep.Id,
            resolvedStep.Times);

        var store = OpenMoodStore(role, env);
        var current = store.GetProfile(profileName);
        var updated = current.Entries
            .Where(e => e.EffectId != entry.EffectId && !string.Equals(e.EffectName, entry.EffectName, StringComparison.OrdinalIgnoreCase))
            .Append(entry)
            .ToArray();
        var saved = new MoodProfile(profileName, updated);
        store.Save(saved);

        WriteJson(new
        {
            command = "mood add",
            readOnly = false,
            role = role.ToString(),
            accountId = AccountIdOf(role),
            profile = saved.Name,
            entry = new
            {
                effectId = entry.EffectId,
                effectName = entry.EffectName,
                minTurns = entry.MinTurns,
                kind = entry.Kind.ToString(),
                id = entry.Id,
                times = entry.Times,
                targetName = resolvedStep.TargetName
            },
            entries = MoodEntriesDocument(saved.Entries)
        });
        return 0;
    }

    private static int MoodRemove(string[] args, Func<string, string?> env)
    {
        StrictOptions.Only(args, ["--role", "--profile", "--effect"], Array.Empty<string>());
        var role = StrictOptions.Role(args);
        var profileName = ReadProfileName(args);
        var effectText = StrictOptions.Value(args, "--effect")
            ?? throw new ArgumentException("--effect ID_OR_NAME is required.");

        var store = OpenMoodStore(role, env);
        var current = store.GetProfile(profileName);
        int effectId;
        if (int.TryParse(effectText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            effectId = parsed;
        }
        else if (current.Entries.FirstOrDefault(e => string.Equals(e.EffectName, effectText.Trim(), StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            effectId = existing.EffectId;
        }
        else
        {
            var catalog = LoadMoodCatalog();
            effectId = MoodParser.ResolveEffect(effectText, catalog).Id;
        }

        var removed = store.Remove(profileName, effectId);
        var after = store.GetProfile(profileName);
        WriteJson(new
        {
            command = "mood remove",
            readOnly = false,
            role = role.ToString(),
            accountId = AccountIdOf(role),
            profile = after.Name,
            effectId,
            removed,
            entries = MoodEntriesDocument(after.Entries)
        });
        return 0;
    }

    private static int MoodClear(string[] args, Func<string, string?> env)
    {
        StrictOptions.Only(args, ["--role", "--profile"], Array.Empty<string>());
        var role = StrictOptions.Role(args);
        var profileName = ReadProfileName(args);
        var store = OpenMoodStore(role, env);
        var cleared = store.Clear(profileName);
        var after = store.GetProfile(profileName);
        WriteJson(new
        {
            command = "mood clear",
            readOnly = false,
            role = role.ToString(),
            accountId = AccountIdOf(role),
            profile = after.Name,
            cleared,
            entries = MoodEntriesDocument(after.Entries)
        });
        return 0;
    }

    private static async Task<int> MoodApplyAsync(string[] args, Func<string, string?> env)
    {
        StrictOptions.Only(args, ["--role", "--profile", "--max-steps"], ["--execute"]);
        var role = StrictOptions.Role(args);
        var profileName = ReadProfileName(args);
        var maxSteps = StrictOptions.Int(args, "--max-steps", MoodExecutor.DefaultMaxSteps, 1, MoodExecutor.HardMaxSteps);
        var execute = HasFlag(args, "--execute");

        var store = OpenMoodStore(role, env);
        var profile = store.GetProfile(profileName);

        if (!execute)
        {
            var (client, session) = await OpenReadOnlyNoReconnectAsync(role);
            await using var _ = client;
            await using var __ = session;
            var previews = await MoodExecutor.PreviewAsync(session, profile);
            WriteJson(new
            {
                command = "mood apply",
                readOnly = true,
                previewOnly = true,
                executed = false,
                role = role.ToString(),
                accountId = AccountIdOf(role),
                profile = profile.Name,
                maxSteps,
                entries = previews.Select(p => new
                {
                    effectId = p.Entry.EffectId,
                    effectName = p.Entry.EffectName,
                    minTurns = p.Entry.MinTurns,
                    kind = p.Entry.Kind.ToString(),
                    id = p.Entry.Id,
                    times = p.Entry.Times,
                    currentTurns = p.CurrentTurns,
                    verdict = p.Verdict
                }).ToArray()
            });
            return 0;
        }

        var (execClient, execSession) = await OpenForActionAsync(role);
        await using var ___ = execClient;
        await using var ____ = execSession;
        var result = await MoodExecutor.ApplyNowAsync(execSession, profile, maxSteps);
        WriteJson(new
        {
            command = "mood apply",
            readOnly = false,
            previewOnly = false,
            executed = true,
            role = role.ToString(),
            accountId = AccountIdOf(role),
            profile = profile.Name,
            maxSteps,
            satisfied = result.Satisfied,
            steps = RecoveryDocument(result.Steps),
            stopReason = result.StopReason
        });
        return result.Satisfied ? 0 : 3;
    }
}
