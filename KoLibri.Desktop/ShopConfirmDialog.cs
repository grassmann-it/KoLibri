using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace KoLibri.Desktop;

/// <summary>Result returned by <see cref="ShopConfirmDialog"/>.</summary>
public sealed record ShopConfirmResult(bool Confirmed, bool HoardingUnlocked);

/// <summary>
/// Explicit confirmation modal for own-shop price and daily-limit updates.
/// When any change lowers an item priced at &gt;= 100,000,000 Meat, the dialog shows a prominent warning banner
/// and locks the Confirm button until the operator explicitly checks the hoarding unlock checkbox.
/// </summary>
public sealed class ShopConfirmDialog : Window
{
    public const string HoardingUnlockLabel =
        "Unlock hoarding protection: I intentionally want to lower item(s) priced at 100,000,000 Meat or more";

    private readonly CheckBox? _hoardingUnlock;
    private readonly Button _confirm = new() { Content = "Confirm changes", IsDefault = true };
    private readonly Button _cancel = new() { Content = "Cancel", IsCancel = true };

    public ShopConfirmDialog(AccountRole role, IReadOnlyList<ShopPendingChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        Changes = changes;
        RequiresHoardingUnlock = LiveMallViewModel.RequiresHoardingUnlock(changes);

        Title = "Confirm shop changes";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _confirm.Classes.Add("primary");
        _cancel.Classes.Add("secondary");

        var root = new StackPanel { Margin = new Thickness(18), Spacing = 12 };
        root.Children.Add(new TextBlock
        {
            Text = $"Save {changes.Count} change(s) to {role}'s store",
            FontWeight = FontWeight.Bold,
            FontSize = 16
        });

        var listPanel = new StackPanel { Spacing = 6 };
        foreach (var change in changes)
        {
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6)
            };
            card[!Border.BackgroundProperty] = this.GetResourceObservable("PanelAltBrush").ToBinding();
            card[!Border.BorderBrushProperty] = this.GetResourceObservable(change.IsLoweringHoarding ? "ErrorBrush" : "BorderBrush").ToBinding();

            var itemStack = new StackPanel { Spacing = 2 };
            itemStack.Children.Add(new TextBlock
            {
                Text = $"{change.ItemName} (#{change.ItemId}) × {change.Quantity:N0}",
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            itemStack.Children.Add(new TextBlock
            {
                Text = $"Price: {change.PriceChangeText}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            if (change.LimitChanged)
            {
                itemStack.Children.Add(new TextBlock
                {
                    Text = $"Daily limit: {change.LimitChangeText}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            card.Child = itemStack;
            listPanel.Children.Add(card);
        }

        root.Children.Add(new ScrollViewer
        {
            MaxHeight = 240,
            Content = listPanel
        });

        if (RequiresHoardingUnlock)
        {
            var hoardingItems = changes.Where(c => c.IsLoweringHoarding).ToArray();
            var banner = new Border
            {
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8)
            };
            banner[!Border.BackgroundProperty] = this.GetResourceObservable("ErrorSoftBrush").ToBinding();
            banner[!Border.BorderBrushProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();

            var warnStack = new StackPanel { Spacing = 4 };
            var warnTitle = new TextBlock
            {
                Text = "Hoarding protection active (>= 100,000,000 Meat)",
                FontWeight = FontWeight.Bold,
                TextWrapping = TextWrapping.Wrap
            };
            warnTitle[!TextBlock.ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
            warnStack.Children.Add(warnTitle);

            foreach (var h in hoardingItems)
            {
                warnStack.Children.Add(new TextBlock
                {
                    Text = string.Create(CultureInfo.InvariantCulture,
                        $"• {h.ItemName}: {h.CurrentPrice:N0} -> {h.NewPrice:N0} Meat"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            _hoardingUnlock = new CheckBox
            {
                Content = new TextBlock { Text = HoardingUnlockLabel, TextWrapping = TextWrapping.Wrap },
                Margin = new Thickness(0, 6, 0, 0)
            };
            Avalonia.Automation.AutomationProperties.SetName(_hoardingUnlock, HoardingUnlockLabel);
            _hoardingUnlock.IsCheckedChanged += (_, _) => UpdateConfirmEnabled();
            warnStack.Children.Add(_hoardingUnlock);

            banner.Child = warnStack;
            root.Children.Add(banner);
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(_cancel);
        buttons.Children.Add(_confirm);
        root.Children.Add(buttons);

        Content = root;

        _confirm.Click += (_, _) =>
        {
            if (CanConfirm) Close(new ShopConfirmResult(true, HoardingUnlocked));
        };
        _cancel.Click += (_, _) => Close((ShopConfirmResult?)null);

        UpdateConfirmEnabled();
    }

    public IReadOnlyList<ShopPendingChange> Changes { get; }
    public bool RequiresHoardingUnlock { get; }
    public bool HoardingUnlocked => _hoardingUnlock?.IsChecked == true;
    public bool CanConfirm => !RequiresHoardingUnlock || HoardingUnlocked;

    /// <summary>Exposed for tests: checks or unchecks the hoarding unlock checkbox.</summary>
    public void SetHoardingUnlocked(bool unlocked)
    {
        if (_hoardingUnlock is not null) _hoardingUnlock.IsChecked = unlocked;
        UpdateConfirmEnabled();
    }

    public bool IsConfirmButtonEnabled => _confirm.IsEnabled;

    private void UpdateConfirmEnabled() => _confirm.IsEnabled = CanConfirm;
}

/// <summary>Compact confirmation modal for taking items back from the own store into inventory.</summary>
public sealed class ShopTakeBackDialog : Window
{
    private readonly NumericUpDown _quantity;
    private readonly Button _takeBack = new() { Content = "Take back", IsDefault = true };
    private readonly Button _cancel = new() { Content = "Cancel", IsCancel = true };

    public ShopTakeBackDialog(AccountRole role, MallStoreRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        Title = "Take back from shop";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _takeBack.Classes.Add("primary");
        _cancel.Classes.Add("secondary");

        var maxQty = Math.Max(1, row.Quantity);
        _quantity = new NumericUpDown
        {
            Minimum = 1,
            Maximum = maxQty,
            Value = maxQty,
            Width = 120,
            FormatString = "0"
        };
        Avalonia.Automation.AutomationProperties.SetName(_quantity, "Quantity to take back");

        var root = new StackPanel { Margin = new Thickness(18), Spacing = 12 };
        root.Children.Add(new TextBlock
        {
            Text = $"Take back {row.ItemName}",
            FontWeight = FontWeight.Bold,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(new TextBlock
        {
            Text = $"{role}'s store · #{row.ItemId} · {row.QuantityText} listed at {row.PriceText}",
            Opacity = 0.75,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });

        var qtyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        qtyRow.Children.Add(new TextBlock { Text = "Quantity:", VerticalAlignment = VerticalAlignment.Center });
        qtyRow.Children.Add(_quantity);
        qtyRow.Children.Add(new TextBlock
        {
            Text = $"(max {maxQty:N0})",
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        });
        root.Children.Add(qtyRow);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(_cancel);
        buttons.Children.Add(_takeBack);
        root.Children.Add(buttons);

        Content = root;

        _takeBack.Click += (_, _) => Close((int?)Math.Clamp((int)(_quantity.Value ?? 1), 1, maxQty));
        _cancel.Click += (_, _) => Close((int?)null);
        Opened += (_, _) => _quantity.Focus();
    }
}
