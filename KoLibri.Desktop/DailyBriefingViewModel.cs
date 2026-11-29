using System.Collections.ObjectModel;
using KoLibri.Daily;

namespace KoLibri.Desktop;

/// <summary>One line of the daily briefing.</summary>
public sealed record DailyBriefingRow
{
    public required string Surface { get; init; }
    public required string Description { get; init; }
    public required string Detail { get; init; }
    /// <summary>open, done, skipped, or an informational state.</summary>
    public required string State { get; init; }
    public bool IsOpen => string.Equals(State, "open", StringComparison.Ordinal);
}

/// <summary>
/// The morning briefing: what the bot intends to do today, derived from
/// the live accounts. This is the screen that replaces KoLmafia's "do
/// everything by hand" — the operator sees the plan and presses one
/// button.
///
/// The briefing reuses the same bridge the CLI and the MCP server use, so
/// the plan is identical no matter which surface asks for it.
/// </summary>
public sealed class DailyBriefingViewModel : DesktopViewModel
{
    private readonly DesktopLiveDataProvider? _provider;
    private readonly AccountRole _role;
    private readonly Func<DesktopSettings> _settings;
    private readonly Func<DateOnly> _today;
    private DesktopDailySnapshot? _lastLive;
    private IReadOnlyList<DailyBriefingRow> _cargoRows = [];
    private int _hermitCloversWanted;
    private bool _topUpBacon;
    private string? _snapshotText;
    private bool _sessionStale;

    public DailyBriefingViewModel(
        AccountRole role = AccountRole.Main,
        DesktopLiveDataProvider? provider = null,
        Func<DesktopSettings>? settings = null,
        Func<DateOnly>? today = null)
    {
        _role = role;
        // Without a provider (tests, design time) the briefing behaves as signed out.
        _provider = provider;
        _settings = settings ?? (() => new DesktopSettings());
        _today = today ?? (() => DailyStepBoard.KolToday());
    }

    /// <summary>The per-account step list (adventure target, egg, rests, booze, spleen, clover check).</summary>
    public ObservableCollection<DailyStepRow> Steps { get; } = new();

    /// <summary>True when the stored session was rejected and no automatic log-in happened.</summary>
    public bool SessionStale
    {
        get => _sessionStale;
        private set { if (SetProperty(ref _sessionStale, value)) OnPropertyChanged(nameof(SessionBannerText)); }
    }

    public string SessionBannerText => SessionStale
        ? $"The session for {_role} has expired. Sign in again to load today's steps."
        : string.Empty;

    /// <summary>Lucky Surprise Eggs in the last loaded inventory.</summary>
    public int EggsOwned => _lastLive?.Count(DailyStepBoard.LuckySurpriseEggItemId) ?? 0;

    /// <summary>Rebuilds the step list from the last live numbers (after a skip or a settings change).</summary>
    public void RebuildSteps()
    {
        Steps.Clear();
        if (_lastLive is null) return;
        foreach (var row in DailyStepBoard.Build(_lastLive, _settings(), _today())) Steps.Add(row);
    }

    public AccountRole Role => _role;

    /// <summary>The saved settings (Cargo pockets, chess opt-in) the daily view shows.</summary>
    public DesktopSettings CurrentSettings => _settings();

    public ObservableCollection<DailyBriefingRow> Rows { get; } = new();

    /// <summary>The live numbers the plan was built from, or the sign-in prompt for an empty signed-out plan.</summary>
    public string SnapshotText => _snapshotText ?? (!HasSteps && !SessionStale && LoadState == DesktopLoadState.Empty
        ? "Sign in to load today's steps." : string.Empty);

    public string SummaryText
    {
        get
        {
            if (!HasPlan)
                return !HasSteps && _snapshotText is not null && !SessionStale && LoadState is DesktopLoadState.Ready or DesktopLoadState.Empty
                    ? "No steps for today." : string.Empty;
            var open = Rows.Count(row => row.IsOpen);
            var done = Rows.Count(row => row.State == "done");
            var skipped = Rows.Count(row => row.State == "skipped");
            return $"{open} open · {done} done" + (skipped > 0 ? $" · {skipped} skipped" : "");
        }
    }

    public bool HasPlan => Rows.Count > 0;
    private bool HasSteps => HasPlan || Steps.Count > 0;

    /// <summary>Loads the live numbers and builds the briefing rows.</summary>
    public async Task LoadAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        LoadState = DesktopLoadState.Loading;
        try
        {
            // The daily numbers are always read fresh (the markers decide what is left today).
            var session = _provider is null ? null : await _provider.SessionAsync(_role, cancellationToken);
            var live = session is null ? null : await DesktopDailySnapshot.ReadAsync(_role, session, cancellationToken);
            if (live is null)
            {
                SessionStale = _provider is not null && await _provider.HasExpiredSessionAsync(_role, cancellationToken);
                _snapshotText = null;
                Rows.Clear();
                Steps.Clear();
                _lastLive = null;
                _cargoRows = [];
                LoadState = DesktopLoadState.Empty;
                return;
            }
            _cargoRows = await CargoTopRowsAsync(session!, live.Run, cancellationToken);
            SessionStale = false;
            _lastLive = live;
            RebuildSteps();

            _snapshotText = $"{live.Meat:N0} Meat · {live.Adventures} adventures · Level {live.Level} · "
                + $"{live.Leaves} Leaves · {live.Clovers} Clovers · {live.Permits} Permits · "
                + $"{live.WorthlessItems} worthless items";

            RebuildRows();

            LoadState = Rows.Count == 0 ? DesktopLoadState.Empty : DesktopLoadState.Ready;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LoadState = DesktopLoadState.Canceled;
            throw;
        }
        catch (SessionExpiredException)
        {
            SessionStale = true;
            Rows.Clear();
            Steps.Clear();
            _lastLive = null;
            _cargoRows = [];
            _snapshotText = null;
            ErrorMessage = SessionBannerText;
            LoadState = DesktopLoadState.Error;
        }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
            LoadState = DesktopLoadState.Error;
        }
        finally
        {
            OnPropertyChanged(nameof(SnapshotText));
            OnPropertyChanged(nameof(SummaryText));
            OnPropertyChanged(nameof(HasPlan));
        }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
        => LoadAsync(forceRefresh: true, cancellationToken);

    internal void SetRunOptions(int hermitCloversWanted, bool topUpBacon)
    {
        if (_hermitCloversWanted == hermitCloversWanted && _topUpBacon == topUpBacon) return;
        _hermitCloversWanted = hermitCloversWanted;
        _topUpBacon = topUpBacon;
        RebuildPlan();
    }

    internal void RebuildPlan()
    {
        RebuildRows();
        OnPropertyChanged(nameof(SummaryText));
    }

    private void RebuildRows()
    {
        if (_lastLive is not { Run: var run }) return;
        var settings = _settings();
        var options = DesktopDailyItems.Options(settings, _hermitCloversWanted);
        var plan = DailyRun.Plan(run, options);

        Rows.Clear();
        Rows.Add(CampfireRow(run, options, plan.Any(step => step.Id == "choice-day-shortner")));
        Rows.Add(HermitRow(run, options, plan.Count(step => step.Id == "choice-clover")));
        Rows.Add(MemeShopRow(run, plan.Count(step => step.Id == DailyInternetShopPlanner.BuyChoiceId), _topUpBacon));
        foreach (var row in ItemRows(run, options, plan)) Rows.Add(row);
        if (CanRankCargo(run, options))
            foreach (var row in _cargoRows) Rows.Add(row);
        if (ExperimentalFeatures.IsEnabled(settings))
            Rows.Add(BuildRow("Arbitrage", "Restock clovers",
                "buy 11-leaf clovers below the price ceiling", "info"));
        Rows.Add(BuildRow("Bacons", "Use the Infinite BACON machine",
            run.BaconMachineUsedToday ? "already used today"
                : run.BaconMachines > 0 ? $"{run.Bacon} BACON in inventory · +{DailyInternetShopPlanner.MachineYield} BACON when used"
                : "no infinite BACON machine",
            run.BaconMachineUsedToday ? "done" : run.BaconMachines > 0 ? "open" : "skipped"));
    }

    private static DailyBriefingRow CampfireRow(DailyRunLive run, DailyRunOptions options, bool planned)
    {
        const string description = "Make a Day Shortener";
        if (run.DayShortenerDoneToday)
            return BuildRow("Campfire", description, "campfire action already completed today", "done");
        if (planned)
            return BuildRow("Campfire", description, $"{run.Leaves} leaves available", "open");
        var reason = run.Leaves < DailyRun.CampfireMinUsefulLeaves
            ? $"too few leaves ({run.Leaves} < {DailyRun.CampfireMinUsefulLeaves})"
            : $"{run.Leaves} leaves (needs {DailyRun.DayShortenerLeafCost} + {options.CampfireReserve} reserve)";
        return BuildRow("Campfire", description, reason, "skipped");
    }

    private static DailyBriefingRow HermitRow(DailyRunLive run, DailyRunOptions options, int planned)
    {
        const string description = "Trade for 11-leaf clovers";
        var stock = $"{run.Clovers} clovers · {run.Permits} permits · {run.WorthlessItems} worthless items";
        var target = Math.Clamp(options.HermitCloversWanted, 0, DailyRun.HermitDailyStock);
        if (run.HermitTradeUnclear)
            return BuildRow("Hermit", description, $"Previous trade is unclear. Check it with daily hermit-reconcile. · {stock}", "skipped");
        if (run.HermitDoneToday || (target > 0 && run.HermitCloversDoneToday >= target))
            return BuildRow("Hermit", description, $"today's trades completed · {stock}", "done");
        if (planned > 0)
            return BuildRow("Hermit", description, $"{planned} trade(s) planned · {stock}", "open");
        return BuildRow("Hermit", description, $"{(target == 0 ? "0 clovers requested" : "no worthless items")} · {stock}", "skipped");
    }

    private static DailyBriefingRow MemeShopRow(DailyRunLive run, int planned, bool topUpBacon)
    {
        const string surface = "Internet Meme Shop";
        const string description = "Buy the daily items";
        var remaining = MemeShopCatalog.DailyItems.Count(item => !run.MemeItemsDoneToday.Contains(item.Name, StringComparer.OrdinalIgnoreCase));
        if (remaining == 0)
            return BuildRow(surface, description, "all daily items bought today", "done");
        if (topUpBacon)
            return BuildRow(surface, description, $"{remaining} daily item(s) left · mall BACON top-up enabled", "open");
        if (planned > 0)
            return BuildRow(surface, description, $"{planned} of {remaining} remaining daily item(s) planned", "open");
        return BuildRow(surface, description, $"{remaining} daily item(s) left · not enough BACON for a purchase", "skipped");
    }

    /// <summary>
    /// Rows for the daily items the account owns (toaster, VIP Klaw, Cargo Cultist Shorts, fancy chess set), with the
    /// same planning as <c>daily run</c>. Items the account does not own get no row.
    /// </summary>
    internal static IEnumerable<DailyBriefingRow> ItemRows(DailyRunLive run, DesktopSettings settings)
    {
        var options = DesktopDailyItems.Options(settings);
        return ItemRows(run, options, DailyRun.Plan(run, options));
    }

    private static IEnumerable<DailyBriefingRow> ItemRows(DailyRunLive run, DailyRunOptions options, IReadOnlyList<DailyStep> plan)
    {
        var notes = DailyItems.Notes(run, options);
        string Note(string step) => string.Join(" ", notes.Where(n => n.Step == step).Select(n => n.Text));
        bool Planned(string id) => plan.Any(s => s.Kind == "daily" && s.Id == id);
        string State(bool done, string id) => done ? "done" : Planned(id) ? "open" : "skipped";
        if (run.HasToaster)
            yield return BuildRow("Toaster", "Use the cheap toaster", Note("toaster"),
                State(run.ToasterDoneToday, global::KoLibri.Daily.DailyItems.StepIds.Toaster));
        if (run.HasVipKey)
            yield return BuildRow("VIP Lounge", "Deluxe Mr. Klaw (3x)", Note("vip"),
                State(run.KlawPullsDoneToday.Count >= global::KoLibri.Daily.DailyItems.VipKlawDailyPulls, global::KoLibri.Daily.DailyItems.StepIds.VipKlaw));
        if (run.HasCargoShorts)
            yield return BuildRow("Cargo Shorts", "Empty one pocket", Note("cargo"),
                State(run.CargoPocketDoneToday, global::KoLibri.Daily.DailyItems.StepIds.CargoPocket));
        if (run.HasFancyChessSet)
            yield return BuildRow("Chess set", "Play one game (opt-in)", Note("chess"),
                State(run.FancyChessDoneToday, global::KoLibri.Daily.DailyItems.StepIds.FancyChess));
    }

    /// <summary>Pricegun lookups while loading the tab (the run itself may do more); cached prices of the KoL day are free.</summary>
    internal const int BriefingPriceLookups = 10;

    private static bool CanRankCargo(DailyRunLive run, DailyRunOptions options)
        => run.HasCargoShorts && !run.CargoPocketDoneToday && DailyItems.CargoModeOf(options) == CargoPocketMode.Auto;

    private async Task<IReadOnlyList<DailyBriefingRow>> CargoTopRowsAsync(KolibriSession session, global::KoLibri.Daily.DailyRunLive run, CancellationToken ct)
    {
        var options = DesktopDailyItems.Options(_settings(), stateDirectory: _provider is null ? null : DesktopDailyItems.StateDirectoryOf(_provider));
        if (!CanRankCargo(run, options))
            return Array.Empty<DailyBriefingRow>();
        try
        {
            var ranking = await global::KoLibri.Daily.DailyItems.RankCargoAsync(session, options, BriefingPriceLookups, ct);
            return CargoRows(ranking).ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new[] { BuildRow("Cargo value", "Ranking unavailable", exception.Message, "info") };
        }
    }

    /// <summary>The top pockets by value (same list as the CLI preview); the chosen one is marked.</summary>
    internal static IEnumerable<DailyBriefingRow> CargoRows(global::KoLibri.Daily.CargoRanking ranking)
    {
        var rank = 0;
        foreach (var c in ranking.Top)
        {
            rank++;
            var unit = c.UnitPrice is { } u ? $"{c.Quantity} × {u:N0}" : $"{c.Quantity} units";
            if (rank == 1) yield return BuildRow("Cargo value", "Pocket availability", ranking.PocketsSource, "info");
            yield return BuildRow($"Cargo #{rank}", $"Pocket {c.Pocket}: {c.Content}", $"{unit} = {c.Value:N0} Meat ({c.Source})",
                ranking.Chosen?.Pocket == c.Pocket ? "chosen" : "candidate");
        }
        if (ranking.Note is { } note)
            yield return BuildRow("Cargo value", "Ranking note", note, "info");
    }

    private static DailyBriefingRow BuildRow(string surface, string description, string detail, string state)
        => new()
        {
            Surface = surface,
            Description = description,
            Detail = detail,
            State = state
        };
}
