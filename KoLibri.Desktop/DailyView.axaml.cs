using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KoLibri.Desktop.ContextMenus;

namespace KoLibri.Desktop;

/// <summary>View for the DailyView tab area; its handlers forward to <see cref="IDailyViewHandlers"/> until the tab worker moves them here.</summary>
public partial class DailyView : UserControl
{
    private IShellHost? _host;
    private IDailyViewHandlers? _handlers;

    public DailyView()
    {
        InitializeComponent();
        this.FindControl<NumericUpDown>("DailyHermitClovers")!.ValueChanged += (_, _) => SyncRunOptions();
        this.FindControl<CheckBox>("DailyBaconTopUp")!.IsCheckedChanged += (_, _) => SyncRunOptions();
    }

    /// <summary>The shell this view reports to (null until the shell attaches).</summary>
    public IShellHost? Host => _host;

    private IDailyStepHandlers? _stepHandlers;
    private DailyBriefingViewModel? _model;
    private bool _itemControlsLoaded;
    private string? _itemError;

    internal Func<string, string, bool, string?>? SaveItemSettings { get; set; }

    /// <summary>Right-click and keyboard menu of the step list.</summary>
    public RowContextMenuController<DailyStepRow>? StepMenu { get; private set; }

    public void Attach(IShellHost host, IDailyViewHandlers handlers)
    {
        _host = host;
        _handlers = handlers;
        _stepHandlers = handlers as IDailyStepHandlers;
        StepMenu = RowContextMenuController<DailyStepRow>.Attach(this.FindControl<ListBox>("DailyStepList")!, BuildStepMenu);
    }

    /// <summary>Shows the steps and the stale-session banner of the account view model.</summary>
    public void Bind(DailyBriefingViewModel model)
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.Rows.CollectionChanged -= OnPlanChanged;
            _model.Steps.CollectionChanged -= OnPlanChanged;
        }
        _model = model;
        this.FindControl<ListBox>("DailyStepList")!.ItemsSource = model.Steps;
        this.FindControl<ListBox>("DailyRows")!.ItemsSource = model.Rows;
        model.PropertyChanged += OnModelChanged;
        model.Rows.CollectionChanged += OnPlanChanged;
        model.Steps.CollectionChanged += OnPlanChanged;
        SyncRunOptions();
        if (!_itemControlsLoaded)
        {
            var settings = model.CurrentSettings;
            this.FindControl<TextBox>("DailyCargoPockets")!.Text = settings.DailyCargoPockets;
            this.FindControl<ComboBox>("DailyCargoMode")!.SelectedIndex = settings.DailyCargoMode switch { "list" => 1, "off" => 2, _ => 0 };
            this.FindControl<CheckBox>("DailyPlayChess")!.IsChecked = settings.DailyPlayChess;
            _itemControlsLoaded = true;
            ApplyItemSettings();
        }
        RenderPlan();
    }

    private void SyncRunOptions()
    {
        var hermitClovers = (int)(this.FindControl<NumericUpDown>("DailyHermitClovers")!.Value ?? 0);
        var topUpBacon = this.FindControl<CheckBox>("DailyBaconTopUp")!.IsChecked == true;
        _model?.SetRunOptions(hermitClovers, topUpBacon);
    }

    private void OnModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DailyBriefingViewModel.SessionStale) or nameof(DailyBriefingViewModel.SessionBannerText)
            or nameof(DailyBriefingViewModel.LoadState) or nameof(DailyBriefingViewModel.SnapshotText))
            RenderPlan();
    }

    private void OnPlanChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RenderPlan();

    private void RenderPlan()
    {
        var stale = _model?.SessionStale == true;
        this.FindControl<Border>("DailyStaleBanner")!.IsVisible = stale;
        this.FindControl<TextBlock>("DailyStaleBannerText")!.Text = _model?.SessionBannerText ?? "";
        this.FindControl<Border>("DailyStepCard")!.IsVisible = !stale && _model?.Steps.Count > 0;
        this.FindControl<Border>("DailyBriefingTable")!.IsVisible = !stale && _model?.HasPlan == true;
        var snapshot = this.FindControl<TextBlock>("DailySnapshotText")!;
        var summary = this.FindControl<TextBlock>("DailySummaryText")!;
        snapshot.Text = _model?.SnapshotText;
        summary.Text = _model?.SummaryText;
        snapshot.IsVisible = !string.IsNullOrEmpty(snapshot.Text);
        summary.IsVisible = !string.IsNullOrEmpty(summary.Text);
        this.FindControl<Border>("DailyBriefingCard")!.IsVisible = !stale && (snapshot.IsVisible || summary.IsVisible);
        var run = this.FindControl<Button>("DailyRunButton")!;
        var reason = _itemError ?? (stale || _model?.HasPlan != true
            ? "Sign in and refresh the daily briefing." : null);
        run.IsEnabled = reason is null && _model?.LoadState != DesktopLoadState.Loading;
        ToolTip.SetTip(run, reason);
        Avalonia.Automation.AutomationProperties.SetHelpText(run, reason);
    }

    private void DailyItemControlsChanged(object? sender, RoutedEventArgs e)
    {
        if (_itemControlsLoaded && ApplyItemSettings() is not null)
        {
            var error = this.FindControl<TextBlock>("DailyItemError")!;
            Dispatcher.UIThread.Post(() =>
            {
                if (error.IsEffectivelyVisible) error.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    internal string? ApplyItemSettings()
    {
        var mode = (this.FindControl<ComboBox>("DailyCargoMode")!.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        var pockets = this.FindControl<TextBox>("DailyCargoPockets")!;
        pockets.IsEnabled = mode == "list";
        var chess = this.FindControl<CheckBox>("DailyPlayChess")!.IsChecked == true;
        _itemError = SaveItemSettings?.Invoke(mode, pockets.Text?.Trim() ?? "", chess);
        var error = this.FindControl<TextBlock>("DailyItemError")!;
        error.Text = _itemError;
        error.IsVisible = _itemError is not null;
        if (_itemError is null) _model?.RebuildPlan();
        RenderPlan();
        return _itemError;
    }

    /// <summary>The entries for a step row. Building runs nothing.</summary>
    public IReadOnlyList<ContextMenuItem> BuildStepMenu(DailyStepRow row)
    {
        var run = ContextMenuItem.Action("Run now", () => _stepHandlers?.DailyStepRun(row)).When(row.CanRun, row.DisabledReason);
        var skip = row.IsSkipped
            ? ContextMenuItem.Action("Undo skip", () => _stepHandlers?.DailyStepSkip(row, skip: false))
            : ContextMenuItem.Action("Skip today", () => _stepHandlers?.DailyStepSkip(row, skip: true))
                .When(!row.IsDone, "This step is already done.");
        return
        [
            run, skip, ContextMenuItem.Separator,
            ContextMenuItem.Action("Copy", () => _host?.CopyTextAsync(row.CopyText))
        ];
    }

    private void DailyStepRunClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DailyStepRow row }) _stepHandlers?.DailyStepRun(row);
    }

    private void DailyLogInClick(object? sender, RoutedEventArgs e) => _ = _host?.NavigateToAsync("Settings");

    private void InitializeComponent() => Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(this);

    private void DailySelectionChanged(object? sender, SelectionChangedEventArgs e) => _handlers?.DailySelectionChanged(sender, e);

    private void DailyRunClick(object? sender, RoutedEventArgs e) => _handlers?.DailyRunClick(sender, e);
}

/// <summary>The step-level handlers the shell offers the Daily view (kept apart from the shared <see cref="IDailyViewHandlers"/>).</summary>
public interface IDailyStepHandlers
{
    void DailyStepRun(DailyStepRow row);
    void DailyStepSkip(DailyStepRow row, bool skip);
}
