using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KoLibri.Desktop.ContextMenus;

namespace KoLibri.Desktop;

/// <summary>View for the AdventuresView tab area; its handlers forward to <see cref="IAdventuresViewHandlers"/> until the tab worker moves them here.</summary>
public partial class AdventuresView : UserControl
{
    private IShellHost? _host;
    private IAdventuresViewHandlers? _handlers;
    private bool _stopItemCatalogWired;
    private KoLmafiaCatalog? _stopItemCatalog;

    public AdventuresView() => InitializeComponent();

    /// <summary>The shell this view reports to (null until the shell attaches).</summary>
    public IShellHost? Host => _host;

    /// <summary>Right-click and keyboard menu of the location list.</summary>
    public RowContextMenuController<LocationPickerEntry>? LocationMenu { get; private set; }

    /// <summary>Set by the shell: starts an adventure (1 turn) or a bounded run (N turns) at a location row.</summary>
    public Action<LocationMenuTarget, int>? AdventureHere { get; set; }

    /// <summary>Set by the shell: the job the batch form describes right now (null when its input is invalid).</summary>
    public Func<AdventureJob?>? CurrentJob { get; set; }

    public void Attach(IShellHost host, IAdventuresViewHandlers handlers)
    {
        _host = host;
        _handlers = handlers;
        LocationMenu = RowContextMenuController<LocationPickerEntry>.Attach(this.FindControl<ListBox>("EncounterLocationsGrid")!,
            entry =>
            {
                if (entry.Location is not { } row) return Array.Empty<ContextMenuItem>();
                var job = CurrentJob?.Invoke();
                var target = new LocationMenuTarget(row.LocationId, row.DisplayName, row.Zone,
                    job?.Turns ?? AdventureJob.DefaultTurns, job?.ItemId);
                return new LocationContextMenu(host, (location, turns) => AdventureHere?.Invoke(location, turns))
                    .Build(target, entry.IsFavorite, () => Picker?.ToggleFavorite(row.LocationId), canRunBatch: job is not null);
            }, preferSelection: true);
    }

    /// <summary>The location picker the list shows (null until the catalog is loaded).</summary>
    public LocationPickerViewModel? Picker { get; private set; }

    /// <summary>Set by the shell: Enter or a double-click chose a location.</summary>
    public Action<EncounterBrowserLocationRow>? LocationChosen { get; set; }

    /// <summary>
    /// Shows <paramref name="picker"/> in the location list: the search box filters as you type, Up/Down move
    /// between rows (from the search box too), Enter chooses or opens a zone, and Ctrl+D toggles a favorite.
    /// </summary>
    public void AttachLocationPicker(LocationPickerViewModel picker)
    {
        ArgumentNullException.ThrowIfNull(picker);
        var list = this.FindControl<ListBox>("EncounterLocationsGrid");
        var search = this.FindControl<TextBox>("EncounterFilterBox");
        var empty = this.FindControl<TextBlock>("LocationPickerEmpty");
        var chosen = this.FindControl<TextBlock>("LocationPickerSelected");
        if (list is null || search is null) return;
        Picker = picker;
        list.ItemsSource = picker.Entries;
        if (this.FindControl<Grid>("LocationPickerOptions") is { } options) options.DataContext = picker;
        var syncing = false;

        void ShowSelection()
        {
            syncing = true;
            try
            {
                list.SelectedItem = picker.Selected;
                if (picker.Selected is { } entry) list.ScrollIntoView(entry);
            }
            finally { syncing = false; }
            if (chosen is not null) chosen.Text = picker.Selected?.AccessibleName ?? string.Empty;
            if (empty is not null)
            {
                empty.Text = picker.EmptyMessage ?? string.Empty;
                empty.IsVisible = picker.EmptyMessage is not null;
            }
        }

        picker.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LocationPickerViewModel.Selected) or nameof(LocationPickerViewModel.EmptyMessage))
                ShowSelection();
            if (e.PropertyName == nameof(LocationPickerViewModel.SearchText) && search.Text != picker.SearchText)
                search.Text = picker.SearchText;
        };
        picker.LocationChosen += (_, row) => LocationChosen?.Invoke(row);
        search.Text = picker.SearchText;
        search.TextChanged += (_, _) => picker.SearchText = search.Text ?? string.Empty;
        search.AddHandler(KeyDownEvent, (_, e) => HandleKey(e), RoutingStrategies.Tunnel);
        list.AddHandler(KeyDownEvent, (_, e) => HandleKey(e), RoutingStrategies.Tunnel);
        // Typing while the list has focus goes to the search box.
        list.AddHandler(TextInputEvent, (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
            search.Text = (search.Text ?? string.Empty) + e.Text;
            search.CaretIndex = search.Text.Length;
            search.Focus();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        list.SelectionChanged += (_, _) =>
        {
            // A rebuild clears the list for a moment; the picker restores its own highlight afterwards.
            if (syncing || list.SelectedItem is null) return;
            picker.Selected = list.SelectedItem as LocationPickerEntry;
        };
        list.AddHandler(Gestures.TappedEvent, (_, e) =>
        {
            if ((e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is LocationPickerEntry { IsHeader: true } header)
                picker.ToggleZone(header.Section);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        list.DoubleTapped += (_, e) =>
        {
            if ((e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is LocationPickerEntry { IsLocation: true })
                picker.Choose();
        };
        list.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { Tag: LocationPickerEntry { Location: { } row } })
            {
                picker.ToggleFavorite(row.LocationId);
                e.Handled = true;
            }
        });
        ShowSelection();

        void HandleKey(KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Down: picker.Move(+1); e.Handled = true; break;
                case Key.Up: picker.Move(-1); e.Handled = true; break;
                case Key.Enter when picker.Selected is { IsHeader: true } header:
                    picker.ToggleZone(header.Section);
                    e.Handled = true;
                    break;
                case Key.Right when picker.Selected is { IsHeader: true } header && !picker.IsSearching:
                    picker.ToggleZone(header.Section, expand: true);
                    e.Handled = true;
                    break;
                case Key.Left when picker.Selected is { IsHeader: true } header && !picker.IsSearching:
                    picker.ToggleZone(header.Section, expand: false);
                    e.Handled = true;
                    break;
                case Key.Enter when picker.SelectedLocation is not null: picker.Choose(); e.Handled = true; break;
                case Key.D when e.KeyModifiers == KeyModifiers.Control && picker.SelectedLocation is { } row:
                    picker.ToggleFavorite(row.LocationId);
                    e.Handled = true;
                    break;
                case Key.Escape when !string.IsNullOrEmpty(search.Text): search.Text = string.Empty; e.Handled = true; break;
            }
        }
    }

    /// <summary>
    /// Attaches catalog-backed autocomplete suggestions ("Name (#ID)") to <c>EncounterBatchItem</c>.
    /// Keeps <c>EncounterBatchItem</c> as a plain <see cref="TextBox"/> and manages the compact
    /// <c>EncounterBatchItemSuggestions</c> list below it.
    /// </summary>
    public void AttachStopItemCatalog(KoLmafiaCatalog? catalog)
    {
        _stopItemCatalog = catalog;
        if (_stopItemCatalogWired) return;
        var box = this.FindControl<TextBox>("EncounterBatchItem");
        var list = this.FindControl<ListBox>("EncounterBatchItemSuggestions");
        if (box is null || list is null) return;
        _stopItemCatalogWired = true;
        var applyingSuggestion = false;
        IReadOnlyList<string> currentSuggestions = Array.Empty<string>();

        void HideSuggestions()
        {
            currentSuggestions = Array.Empty<string>();
            list.ItemsSource = null;
            list.SelectedIndex = -1;
            list.IsVisible = false;
        }

        void ApplySuggestion(string suggestion)
        {
            applyingSuggestion = true;
            try
            {
                box.Text = suggestion;
                box.CaretIndex = suggestion.Length;
            }
            finally
            {
                applyingSuggestion = false;
            }
            HideSuggestions();
            box.Focus();
        }

        box.TextChanged += (_, _) =>
        {
            if (applyingSuggestion) return;
            var suggestions = AdventureJob.SuggestItems(box.Text, _stopItemCatalog);
            if (suggestions.Count == 0)
            {
                HideSuggestions();
                return;
            }
            currentSuggestions = suggestions;
            list.ItemsSource = suggestions;
            list.SelectedIndex = -1;
            list.IsVisible = true;
        };

        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!list.IsVisible || currentSuggestions.Count == 0) return;
            switch (e.Key)
            {
                case Key.Down:
                    list.SelectedIndex = list.SelectedIndex < 0
                        ? 0
                        : Math.Min(list.SelectedIndex + 1, currentSuggestions.Count - 1);
                    if (list.SelectedItem is not null) list.ScrollIntoView(list.SelectedItem);
                    e.Handled = true;
                    break;
                case Key.Up:
                    list.SelectedIndex = list.SelectedIndex <= 0 ? 0 : list.SelectedIndex - 1;
                    if (list.SelectedItem is not null) list.ScrollIntoView(list.SelectedItem);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    // Only an explicitly marked row is taken; with no marked row Enter keeps its normal meaning.
                    if (list.SelectedIndex >= 0 && list.SelectedItem is string chosen)
                    {
                        ApplySuggestion(chosen);
                        e.Handled = true;
                    }
                    break;
                case Key.Escape:
                    HideSuggestions();
                    e.Handled = true;
                    break;
            }
        }, RoutingStrategies.Tunnel);

        // A press inside the list may move focus away from the field before the tap arrives; never hide then.
        var pointerInList = false;
        list.AddHandler(InputElement.PointerPressedEvent, (_, _) => pointerInList = true,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(InputElement.PointerReleasedEvent,
            (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => pointerInList = false,
                Avalonia.Threading.DispatcherPriority.Background),
            RoutingStrategies.Bubble, handledEventsToo: true);

        bool IsInsideSuggestions(object? focused)
            => focused is Control c && (ReferenceEquals(c, list) || ReferenceEquals(c, box)
                                        || c.FindAncestorOfType<ListBox>(includeSelf: true) == list);

        // Focus left the field or the suggestions list: close unless focus stays inside the pair.
        void ScheduleHideIfFocusLeft() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!list.IsVisible || pointerInList) return;
            if (IsInsideSuggestions(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement())) return;
            HideSuggestions();
        }, Avalonia.Threading.DispatcherPriority.Input);

        box.LostFocus += (_, _) => ScheduleHideIfFocusLeft();
        list.LostFocus += (_, _) => ScheduleHideIfFocusLeft();

        list.AddHandler(Gestures.TappedEvent, (_, e) =>
        {
            if ((e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is string chosen)
            {
                ApplySuggestion(chosen);
                e.Handled = true;
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is string chosen)
            {
                ApplySuggestion(chosen);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                HideSuggestions();
                box.Focus();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
    }

    private void InitializeComponent() => Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(this);

    private void RefreshClick(object? sender, RoutedEventArgs e) => _handlers?.RefreshClick(sender, e);

    private void OpenFriarsClick(object? sender, RoutedEventArgs e) => _handlers?.OpenFriarsClick(sender, e);

    private void FriarRitualClick(object? sender, RoutedEventArgs e) => _handlers?.FriarRitualClick(sender, e);

    private void FriarBlessingClick(object? sender, RoutedEventArgs e) => _handlers?.FriarBlessingClick(sender, e);

    private void CombatRunClick(object? sender, RoutedEventArgs e) => _handlers?.CombatRunClick(sender, e);
}
