using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KoLibri.Desktop.ContextMenus;

namespace KoLibri.Desktop;

/// <summary>
/// Mall search first, own shop as a lazily loaded store manager sub-section.
/// The host calls <see cref="Attach"/> whenever the account role (and so the
/// view models) changes, <see cref="FocusSearch"/> when the tab opens and
/// <see cref="RefreshAsync"/> for F5.
/// </summary>
public partial class MallSearchView : UserControl
{
    private MallSearchViewModel? _search;
    private LiveMallViewModel? _own;
    private bool _ownLoaded;

    public MallSearchView() => InitializeComponent();

    private async void ReconcileClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_search is not null) await _search.ReconcileUnclearAsync();
    }

    public void Attach(MallSearchViewModel search, LiveMallViewModel own)
    {
        _own?.CancelPriceCheck();
        _search = search;
        _own = own;
        _ownLoaded = false;
        DataContext = search;
        search.RefreshUnclear();
        OwnShopPanel.DataContext = own;
        OwnShopExpander.IsExpanded = false;
    }

    /// <summary>Right-click and keyboard menu of the offer list.</summary>
    public RowContextMenuController<MallOfferRow>? OfferMenu { get; private set; }

    /// <summary>Adds the row context menu; the shell calls it once.</summary>
    public void AttachMenu(IShellHost host)
        => OfferMenu = RowContextMenuController<MallOfferRow>.Attach(this.FindControl<ListBox>("OfferList")!,
            row => new MallOfferContextMenu(host,
                    () => _search is null ? Task.CompletedTask : _search.RequestBuyAsync(row),
                    () => _search is null ? Task.CompletedTask : _search.SearchItemAsync(row.ItemId, row.ItemName))
                .Build(new OfferMenuTarget(row.ItemId, row.ItemName, row.ShopName, row.UnitPrice, row.CanBuy)
                {
                    ShopId = row.ShopId, SellerName = row.SellerName
                }));

    public void FocusSearch() => Dispatcher.UIThread.Post(() =>
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }, DispatcherPriority.Input);

    /// <summary>Cancels any running own-shop price check (called on window close or role switch).</summary>
    public void CancelOwnShop() => _own?.CancelPriceCheck();

    /// <summary>F5: refreshes the active search, and the own shop when it is open.</summary>
    public async Task RefreshAsync()
    {
        if (_search is null) return;
        if (_search.CanRefresh) await _search.RefreshAsync();
        if (OwnShopExpander.IsExpanded && _own is not null && !_own.IsOwnShopBusy) await _own.RefreshAsync();
    }

    private async void SearchClick(object? sender, RoutedEventArgs e)
    {
        if (_search is not null) await _search.SearchAsync();
    }

    private async void SearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _search is null) return;
        e.Handled = true;
        await _search.SearchAsync();
    }

    private async void CloverClick(object? sender, RoutedEventArgs e)
    {
        if (_search is not null) await _search.SearchCloverAsync();
    }

    private void SortClick(object? sender, RoutedEventArgs e)
    {
        if (_search is not null && sender is Button { Tag: string tag } && Enum.TryParse<MallOfferSort>(tag, out var column))
            _search.SortBy(column);
    }

    private void CancelClick(object? sender, RoutedEventArgs e) => _search?.Cancel();

    private async void ChoiceClick(object? sender, RoutedEventArgs e) => await PickSelectedAsync();
    private async void ChoiceActivated(object? sender, TappedEventArgs e) => await PickSelectedAsync();

    private async void ChoiceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await PickSelectedAsync();
    }

    private async Task PickSelectedAsync()
    {
        if (_search is not null && ChoiceList.SelectedItem is MallItemChoice choice)
            await _search.PickItemAsync(choice);
    }

    private async void BuyClick(object? sender, RoutedEventArgs e)
    {
        if (_search is not null && (sender as Control)?.DataContext is MallOfferRow row)
            await _search.RequestBuyAsync(row);
    }

    private async void OwnShopExpanded(object? sender, RoutedEventArgs e)
    {
        if (_ownLoaded || _own is null) return;
        _ownLoaded = true;
        if (_own.Rows.Count == 0)
            await _own.LoadAsync();
    }

    private async void OwnShopReloadClick(object? sender, RoutedEventArgs e)
    {
        var own = _own;
        if (own is null || own.IsOwnShopBusy) return;
        _ownLoaded = true;
        await own.RefreshAsync();
    }

    private async void OwnShopCheckPricesClick(object? sender, RoutedEventArgs e)
    {
        var own = _own;
        if (own is not null && !own.IsOwnShopBusy) await own.CheckPricesAsync();
    }

    private void OwnShopCancelCheckClick(object? sender, RoutedEventArgs e)
        => _own?.CancelPriceCheck();

    private void OwnShopApplySuggestionsClick(object? sender, RoutedEventArgs e)
        => _own?.ApplySuggestions();

    private void OwnShopResetClick(object? sender, RoutedEventArgs e)
    {
        if (_own is not null && !_own.IsOwnShopBusy) _own.ResetEdits();
    }

    private async void OwnShopSaveClick(object? sender, RoutedEventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        await OwnShopActionFlow.SaveAsync(
            () => _own,
            () => owner.IsVisible,
            (role, changes) => new ShopConfirmDialog(role, changes).ShowDialog<ShopConfirmResult?>(owner));
    }

    private async void OwnShopTakeBackClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MallStoreRow row) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        await OwnShopActionFlow.TakeBackAsync(
            () => _own,
            () => owner.IsVisible,
            row,
            (role, r) => new ShopTakeBackDialog(role, r).ShowDialog<int?>(owner));
    }

    private async void OwnShopAddInventoryClick(object? sender, RoutedEventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        await OwnShopActionFlow.AddFromInventoryAsync(
            () => _own,
            () => owner.IsVisible,
            (role, items) => new ShopAddInventoryDialog(role, items).ShowDialog<ShopAddRequest?>(owner));
    }

    private async void OwnShopDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control src
            && (src is TextBox || src is Button || src.FindAncestorOfType<TextBox>() is not null || src.FindAncestorOfType<Button>() is not null))
            return;
        if (_search is null || OwnShopRows.SelectedItem is not MallStoreRow row) return;
        _search.SearchText = row.ItemName;
        await _search.SearchAsync();
    }
}

/// <summary>
/// Account- and window-lifetime-bound orchestration for own-shop modal flows (Save, Take-back, Add from inventory).
/// Captures the active <see cref="LiveMallViewModel"/> and owner visibility before every await so a role switch or
/// window close can never dispatch a write against the wrong account or crash an <c>async void</c> handler.
/// </summary>
internal static class OwnShopActionFlow
{
    public static async Task SaveAsync(
        Func<LiveMallViewModel?> getCurrentOwn,
        Func<bool> isOwnerVisible,
        Func<AccountRole, IReadOnlyList<ShopPendingChange>, Task<ShopConfirmResult?>> showConfirm)
    {
        var own = getCurrentOwn();
        if (own is null || !isOwnerVisible() || own.IsOwnShopBusy || own.HasInvalidDrafts) return;
        var confirmedChanges = own.GetPendingChanges().ToArray();
        if (confirmedChanges.Length == 0) return;
        try
        {
            var decision = await showConfirm(own.Role, confirmedChanges);
            if (decision is not { Confirmed: true }) return;
            if (!isOwnerVisible() || !ReferenceEquals(getCurrentOwn(), own)) return;
            await own.SaveChangesAsync(confirmedChanges, hoardingUnlocked: decision.HoardingUnlocked);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            own.ReportActionError($"Could not save shop changes: {ex.Message}");
        }
    }

    public static async Task TakeBackAsync(
        Func<LiveMallViewModel?> getCurrentOwn,
        Func<bool> isOwnerVisible,
        MallStoreRow row,
        Func<AccountRole, MallStoreRow, Task<int?>> showTakeBack)
    {
        var own = getCurrentOwn();
        if (own is null || !isOwnerVisible() || own.IsOwnShopBusy) return;
        if (!int.TryParse(row.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
            return;
        try
        {
            var qty = await showTakeBack(own.Role, row);
            if (qty is not > 0) return;
            if (!isOwnerVisible() || !ReferenceEquals(getCurrentOwn(), own)) return;
            await own.TakeBackAsync(itemId, qty.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            own.ReportActionError($"Could not take items back: {ex.Message}");
        }
    }

    public static async Task AddFromInventoryAsync(
        Func<LiveMallViewModel?> getCurrentOwn,
        Func<bool> isOwnerVisible,
        Func<AccountRole, IReadOnlyList<DesktopInventoryItem>, Task<ShopAddRequest?>> showAdd)
    {
        var own = getCurrentOwn();
        if (own is null || !isOwnerVisible() || own.IsOwnShopBusy) return;
        try
        {
            var snapshot = await own.LoadInventoryForAddAsync(forceRefresh: true);
            if (!isOwnerVisible() || !ReferenceEquals(getCurrentOwn(), own)) return;
            if (!snapshot.HasSession)
            {
                await own.LoadAsync();
                return;
            }
            var request = await showAdd(own.Role, snapshot.Items);
            if (request is null) return;
            if (!isOwnerVisible() || !ReferenceEquals(getCurrentOwn(), own)) return;
            await own.AddFromInventoryAsync(request.ItemId, request.Quantity, request.Price, request.LimitPerDay);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            own.ReportActionError($"Could not add from inventory: {ex.Message}");
        }
    }
}
