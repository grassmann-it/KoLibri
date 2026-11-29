using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace KoLibri.Desktop;

/// <summary>Validated request emitted by <see cref="ShopAddInventoryDialog"/>.</summary>
public sealed record ShopAddRequest(int ItemId, string ItemName, int Quantity, long Price, int LimitPerDay);

/// <summary>
/// Modal dialog to pick an item from the active role's inventory and list it in the own mall store,
/// with search, quantity (1..owned), price (&gt;= 100 plus a Hoard 999,999,999 quick button), daily limit and live preview.
/// </summary>
public sealed class ShopAddInventoryDialog : Window
{
    public const long HoardQuickPrice = 999_999_999L;

    private readonly IReadOnlyList<DesktopInventoryItem> _allItems;
    private readonly ObservableCollection<DesktopInventoryItem> _filtered = new();
    private readonly TextBox _search = new() { Watermark = "Search inventory by item name or ID" };
    private readonly ListBox _itemList = new() { MaxHeight = 190 };
    private readonly TextBox _quantity = new() { Text = "1", Width = 95 };
    private readonly Button _allQtyButton = new() { Content = "All" };
    private readonly TextBox _price = new() { Watermark = "100 – 999,999,999", Width = 140 };
    private readonly Button _hoardPriceButton = new() { Content = "Hoard (999,999,999)" };
    private readonly TextBox _limit = new() { Text = "0", Width = 80, Watermark = "0 = unlimited" };
    private readonly TextBlock _preview = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _addButton = new() { Content = "Add to shop", IsDefault = true };
    private readonly Button _cancelButton = new() { Content = "Cancel", IsCancel = true };

    public ShopAddInventoryDialog(AccountRole role, IReadOnlyList<DesktopInventoryItem> inventoryItems)
    {
        ArgumentNullException.ThrowIfNull(inventoryItems);
        _allItems = inventoryItems.Where(i => i.Quantity > 0).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToArray();

        Title = $"Add from {role} inventory";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _addButton.Classes.Add("primary");
        _cancelButton.Classes.Add("secondary");
        _allQtyButton.Classes.Add("secondary");
        _hoardPriceButton.Classes.Add("secondary");
        _error[!TextBlock.ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();

        Avalonia.Automation.AutomationProperties.SetName(_search, "Search inventory items");
        Avalonia.Automation.AutomationProperties.SetName(_itemList, "Inventory items");
        Avalonia.Automation.AutomationProperties.SetName(_quantity, "Quantity to list");
        Avalonia.Automation.AutomationProperties.SetName(_price, "Price in Meat");
        Avalonia.Automation.AutomationProperties.SetName(_limit, "Daily purchase limit");

        _itemList.ItemsSource = _filtered;
        _itemList.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<DesktopInventoryItem>((item, _) =>
            new TextBlock
            {
                Text = item is null ? string.Empty : $"{item.Name} (×{item.Quantity:N0}) [#{item.ItemId}]",
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2)
            });

        var root = new StackPanel { Margin = new Thickness(18), Spacing = 10 };
        root.Children.Add(new TextBlock
        {
            Text = $"List an item from {role}'s inventory",
            FontWeight = FontWeight.Bold,
            FontSize = 16
        });
        root.Children.Add(_search);
        root.Children.Add(_itemList);

        var qtyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        qtyRow.Children.Add(new TextBlock { Text = "Quantity:", Width = 80, VerticalAlignment = VerticalAlignment.Center });
        qtyRow.Children.Add(_quantity);
        qtyRow.Children.Add(_allQtyButton);
        root.Children.Add(qtyRow);

        var priceRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        priceRow.Children.Add(new TextBlock { Text = "Price:", Width = 80, VerticalAlignment = VerticalAlignment.Center });
        priceRow.Children.Add(_price);
        priceRow.Children.Add(_hoardPriceButton);
        root.Children.Add(priceRow);

        var limitRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        limitRow.Children.Add(new TextBlock { Text = "Limit/day:", Width = 80, VerticalAlignment = VerticalAlignment.Center });
        limitRow.Children.Add(_limit);
        limitRow.Children.Add(new TextBlock { Text = "(0 = unlimited)", Opacity = 0.7, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(limitRow);

        root.Children.Add(_preview);
        root.Children.Add(_error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(_cancelButton);
        buttons.Children.Add(_addButton);
        root.Children.Add(buttons);

        Content = root;

        _search.TextChanged += (_, _) => ApplyFilter();
        _itemList.SelectionChanged += (_, _) =>
        {
            if (SelectedItem is { } item && int.TryParse(_quantity.Text, out var q) && q > item.Quantity)
                _quantity.Text = item.Quantity.ToString(CultureInfo.InvariantCulture);
            RefreshValidation();
        };
        _quantity.TextChanged += (_, _) => RefreshValidation();
        _price.TextChanged += (_, _) => RefreshValidation();
        _limit.TextChanged += (_, _) => RefreshValidation();

        _allQtyButton.Click += (_, _) =>
        {
            if (SelectedItem is { } item)
                _quantity.Text = item.Quantity.ToString(CultureInfo.InvariantCulture);
        };
        _hoardPriceButton.Click += (_, _) =>
        {
            _price.Text = HoardQuickPrice.ToString(CultureInfo.InvariantCulture);
        };
        _addButton.Click += (_, _) =>
        {
            if (TryBuildRequest(out var req, out _)) Close(req);
        };
        _cancelButton.Click += (_, _) => Close((ShopAddRequest?)null);

        ApplyFilter();
        if (_filtered.Count > 0) _itemList.SelectedIndex = 0;
        RefreshValidation();
        Opened += (_, _) => _search.Focus();
    }

    private DesktopInventoryItem? SelectedItem => _itemList.SelectedItem as DesktopInventoryItem;

    private void ApplyFilter()
    {
        var term = (_search.Text ?? string.Empty).Trim();
        var prev = SelectedItem;
        _filtered.Clear();
        foreach (var item in _allItems)
        {
            if (string.IsNullOrEmpty(term)
                || item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.ItemId, term, StringComparison.Ordinal))
            {
                _filtered.Add(item);
            }
        }
        if (prev is not null && _filtered.Contains(prev))
            _itemList.SelectedItem = prev;
        else if (_filtered.Count > 0)
            _itemList.SelectedIndex = 0;
        RefreshValidation();
    }

    private bool TryBuildRequest(out ShopAddRequest? request, out string? error)
    {
        request = null;
        if (SelectedItem is not { } item)
        {
            error = _allItems.Count == 0 ? "No items found in inventory." : "Select an inventory item.";
            return false;
        }
        if (!int.TryParse(item.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
        {
            error = $"Invalid item ID '{item.ItemId}'.";
            return false;
        }
        if (!int.TryParse((_quantity.Text ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var qty)
            || qty < 1 || qty > item.Quantity)
        {
            error = $"Quantity must be between 1 and {item.Quantity:N0}.";
            return false;
        }
        if (!MallStoreRow.TryParsePrice(_price.Text, out var price))
        {
            error = "Price must be between 100 and 999,999,999 Meat.";
            return false;
        }
        if (!MallStoreRow.TryParseLimit(_limit.Text, out var limit))
        {
            error = "Daily limit must be 0 (unlimited) or a positive whole number.";
            return false;
        }
        error = null;
        request = new ShopAddRequest(itemId, item.Name, qty, price, limit);
        return true;
    }

    private void RefreshValidation()
    {
        var valid = TryBuildRequest(out var req, out var error);
        _addButton.IsEnabled = valid;
        _allQtyButton.IsEnabled = SelectedItem is not null;
        _error.Text = error ?? string.Empty;
        _error.IsVisible = !valid;
        if (valid && req is not null)
        {
            var limitNote = req.LimitPerDay > 0 ? $"limit {req.LimitPerDay}/day" : "unlimited";
            var hoardNote = req.Price >= ShopRepricer.HoardingPriceThreshold ? " · Hoarding price" : string.Empty;
            _preview.Text = string.Create(CultureInfo.InvariantCulture,
                $"Preview: list {req.Quantity:N0} × {req.ItemName} at {req.Price:N0} Meat ({limitNote}{hoardNote})");
            _preview.IsVisible = true;
        }
        else
        {
            _preview.Text = string.Empty;
            _preview.IsVisible = false;
        }
    }
}
