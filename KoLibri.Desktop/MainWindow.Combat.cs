using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;


namespace KoLibri.Desktop;

public partial class MainWindow
{
    private async Task LoadCombatCatalogAsync(CancellationToken cancellationToken)
    {
        if (_combatCatalogLoaded) return;
        await _autoCombat.LoadAsync(cancellationToken);
        if (_settingsModel is { } model) _autoCombat.RestoreSelection(model.Settings.Combat);
        _combatCatalogLoaded = true;
        CombatTargetFilterChanged(null, null);
        if (_combatSkillPicker is not null)
        {
            _combatSkillPicker.ItemsSource = _autoCombat.Skills;
            _combatSkillPicker.ItemTemplate = BuildOptionTemplate();
        }
        if (_combatItemPicker is not null)
        {
            _combatItemPicker.ItemsSource = _autoCombat.Items;
            _combatItemPicker.ItemTemplate = BuildOptionTemplate();
        }
        if (_combatSkillList is not null) _combatSkillList.ItemsSource = _autoCombat.SelectedSkills;
        if (_combatItemList is not null) _combatItemList.ItemsSource = _autoCombat.SelectedItems;
    }

    private static Avalonia.Controls.Templates.IDataTemplate BuildOptionTemplate()
        => new Avalonia.Controls.Templates.FuncDataTemplate<CombatOption>((option, _) =>
            new TextBlock { Text = option?.Name ?? string.Empty, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 2) });

    private void CombatTargetFilterChanged(object? sender, TextChangedEventArgs? e)
    {
        if (!_combatCatalogLoaded || _combatTargetList is not { } list) return;
        var filter = this.FindControl<TextBox>("CombatTargetFilter")?.Text;
        list.ItemsSource = _autoCombat.FindTargets(filter).ToArray();
        list.SelectedItem = _autoCombat.SelectedTarget;
    }

    private void CombatTargetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_combatTargetList?.SelectedItem is CombatTarget target)
            _autoCombat.SelectedTarget = target;
    }

    private void CombatSkillPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_combatSkillPicker?.SelectedItem is not CombatOption skill) return;
        _autoCombat.SelectedSkill = skill;
        _combatSkillPicker.SelectedItem = null;
    }

    private void CombatItemPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_combatItemPicker?.SelectedItem is not CombatOption item) return;
        _autoCombat.SelectedItem = item;
        _combatItemPicker.SelectedItem = null;
    }

    private void CombatOptionRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CombatOption option }) RemoveCombatOption(option);
    }

    private void CombatOptionListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Delete or Key.Back) || sender is not ListBox { SelectedItem: CombatOption option }) return;
        RemoveCombatOption(option);
        e.Handled = true;
    }

    private void RemoveCombatOption(CombatOption option)
    {
        if (option.Kind == "skill") _autoCombat.RemoveSkill(option);
        else _autoCombat.RemoveItem(option);
    }

    private void CombatAbortChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (e.NewValue is { } value && _settingsModel is { } model && value != model.HpStopPercent)
            model.HpStopPercent = value;
    }

    private void CombatRoundsChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (e.NewValue is { } value && _settingsModel is { } model && value != model.MaxCombatRounds)
            model.MaxCombatRounds = value;
    }

    public async void CombatRunClick(object? sender, RoutedEventArgs e)
    {
        if (_encounterBrowser is not { Session: { } session } pane || !session.CanFight)
        {
            const string message = "Open a fight before using auto-combat.";
            if (_combatRunStatusText is not null) _combatRunStatusText.Text = message;
            UpdateEncounterStatus(message);
            return;
        }

        await LoadCombatCatalogAsync(CancellationToken.None);
        await pane.FightCurrentAsync(_autoCombat.SelectedTarget, _autoCombat.BuildBatchPolicy(),
            _autoCombat.MaxRounds, _autoCombat.AbortHpPercent);
        if (_combatRunStatusText is not null && ReferenceEquals(pane.Session, session))
            _combatRunStatusText.Text = session.LastMessage;
        RefreshEncounterStepLog();
    }
}
