using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;


namespace KoLibri.Desktop;

public partial class MainWindow
{
    private async void ReadKoLmailInboxClick(object? sender, RoutedEventArgs e)
        => await ReadKoLmailPageAsync(MailFolder.Inbox, 1);

    private async void ReadKoLmailSavedClick(object? sender, RoutedEventArgs e)
        => await ReadKoLmailPageAsync(MailFolder.Saved, 1);

    private async void ReadKoLmailOutboxClick(object? sender, RoutedEventArgs e)
        => await ReadKoLmailPageAsync(MailFolder.Outbox, 1);

    private async void PreviousKoLmailPageClick(object? sender, RoutedEventArgs e)
        => await ReadKoLmailPageAsync(_koLmailFolder, _koLmailPage - 1);

    private async void NextKoLmailPageClick(object? sender, RoutedEventArgs e)
        => await ReadKoLmailPageAsync(_koLmailFolder, _koLmailPage + 1);

    private async Task ReadKoLmailPageAsync(MailFolder folder, int page)
    {
        var role = _selectedRole;
        var current = _accountToken;
        await RunBusyOperationAsync("Reading KoLmail", async token =>
        {
            var inbox = await _live.ReadMailboxPageAsync(role, folder, page, token);
            if (role != _selectedRole || !ReferenceEquals(current, _accountToken)) return;
            if (inbox is null)
            {
                if (this.FindControl<TextBlock>("KoLmailInboxStatus") is { } loginStatus)
                    loginStatus.Text = "Sign in to read KoLmail.";
                return;
            }
            ShowKoLmailPage(folder, inbox);
        });
    }

    private void ShowKoLmailPage(MailFolder folder, MailPage inbox)
    {
        _koLmailFolder = folder;
        SetKoLmailNavigation(inbox.Page, inbox.PageCount > inbox.Page);
        var entries = inbox.Entries.Select(entry => KoLMailEntry.From(entry, folder)).ToArray();
        if (this.FindControl<ListBox>("KoLmailInboxRows") is { } rows)
        {
            rows.ItemsSource = entries;
            rows.SelectedIndex = -1;
        }
        UpdateKoLmailSelection();
        if (this.FindControl<TextBlock>("KoLmailInboxStatus") is { } status)
            status.Text = entries.Length == 0 ? $"{folder} is empty."
                : $"{(folder == MailFolder.Inbox ? "" : $"{folder} · ")}Page {inbox.Page} · {entries.Length} messages.";
    }

    private async void SaveKoLmailClick(object? sender, RoutedEventArgs e)
    {
        var status = this.FindControl<TextBlock>("KoLmailInboxStatus")!;
        if (_koLmailFolder != MailFolder.Inbox
            || this.FindControl<ListBox>("KoLmailInboxRows")?.SelectedItem is not KoLMailEntry message)
        {
            status.Text = "Select a message from the inbox to save it.";
            return;
        }

        var role = _selectedRole;
        var current = _accountToken;
        await RunBusyOperationAsync("Saving KoLmail", async token =>
        {
            await _live.SaveInboxMessageAsync(role, message.Id, token);
            var saved = await _live.ReadMailboxPageAsync(role, MailFolder.Saved, 1, token);
            if (role != _selectedRole || !ReferenceEquals(current, _accountToken)) return;
            if (saved is not null && saved.Entries.Any(entry => entry.Id == message.Id))
                ShowKoLmailPage(MailFolder.Saved, saved);
            else
                status.Text = "Save was unconfirmed. Check Saved mail.";
        });
    }

    private void KoLmailSelectionChanged(object? sender, SelectionChangedEventArgs e)
        => UpdateKoLmailSelection();

    private void UpdateKoLmailSelection()
    {
        SetKoLmailDeleteConfirmation(false);
        var selected = this.FindControl<ListBox>("KoLmailInboxRows")?.SelectedItem is KoLMailEntry;
        if (this.FindControl<Button>("KoLmailSave") is { } save)
            save.IsEnabled = selected && _koLmailFolder == MailFolder.Inbox;
        if (this.FindControl<Button>("KoLmailDelete") is { } delete)
            delete.IsEnabled = selected;
    }

    private void SetKoLmailDeleteConfirmation(bool visible)
    {
        if (this.FindControl<Button>("KoLmailConfirmDelete") is { } confirm)
            confirm.IsVisible = visible;
    }

    private void DeleteKoLmailClick(object? sender, RoutedEventArgs e)
    {
        if (_refreshCancellation is null && this.FindControl<ListBox>("KoLmailInboxRows")?.SelectedItem is KoLMailEntry)
            SetKoLmailDeleteConfirmation(true);
    }

    private async void ConfirmDeleteKoLmailClick(object? sender, RoutedEventArgs e)
    {
        if (BusyBlocked() || sender is not Button { IsVisible: true }
            || this.FindControl<ListBox>("KoLmailInboxRows")?.SelectedItem is not KoLMailEntry entry)
            return;

        SetKoLmailDeleteConfirmation(false);
        var role = _selectedRole;
        var current = _accountToken;
        var folder = _koLmailFolder;
        await RunBusyOperationAsync("Deleting KoLmail", async token =>
        {
            await _live.DeleteMailboxMessageAsync(role, folder, entry.Id, token);
            var snapshot = await _live.ReadMailboxPageAsync(role, folder, 1, token);
            if (snapshot is not null && role == _selectedRole && ReferenceEquals(current, _accountToken))
                ShowKoLmailPage(folder, snapshot);
        });
    }

    private async void SendKoLmailClick(object? sender, RoutedEventArgs e)
    {
        if (BusyBlocked() || sender is not Button send) return;

        var recipientBox = this.FindControl<TextBox>("KoLmailRecipient")!;
        var messageBox = this.FindControl<TextBox>("KoLmailMessage")!;
        var status = this.FindControl<TextBlock>("KoLmailSendStatus")!;
        var recipient = recipientBox.Text;
        var message = messageBox.Text ?? string.Empty;
        var attachmentBox = this.FindControl<TextBox>("KoLmailAttachments")!;
        var meatBox = this.FindControl<TextBox>("KoLmailMeat")!;
        var attachments = new List<InventoryItem>();
        var itemIds = new HashSet<int>();
        foreach (var line in (attachmentBox.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (pair.Length != 2 || !int.TryParse(pair[0], out var id) || id <= 0
                || !int.TryParse(pair[1], out var quantity) || quantity <= 0 || !itemIds.Add(id) || attachments.Count == 11)
            {
                status.Text = "Enter up to 11 distinct item IDs and positive quantities, one pair per line.";
                return;
            }
            attachments.Add(new InventoryItem(id, id.ToString(System.Globalization.CultureInfo.InvariantCulture), quantity));
        }

        long meat = 0;
        if (!string.IsNullOrWhiteSpace(meatBox.Text) && (!long.TryParse(meatBox.Text, out meat) || meat < 0))
        {
            status.Text = "Enter a nonnegative whole Meat amount.";
            return;
        }

        if (string.IsNullOrWhiteSpace(recipient) || (string.IsNullOrWhiteSpace(message) && attachments.Count == 0 && meat == 0))
        {
            status.Text = "Enter a recipient and a message or attachment.";
            return;
        }

        var role = _selectedRole;
        send.IsEnabled = false;
        recipientBox.IsEnabled = messageBox.IsEnabled = attachmentBox.IsEnabled = meatBox.IsEnabled = false;
        status.Text = $"Sending as {role}…";
        try
        {
            await RunBusyOperationAsync("Sending KoLmail", async token =>
            {
                if (!await _live.SendKoLmailAsync(role, recipient, message, attachments, meat, token)) return;
                status.Text = $"Message sent as {role}.";
                recipientBox.Text = string.Empty;
                messageBox.Text = attachmentBox.Text = meatBox.Text = string.Empty;
            });
            if (status.Text == $"Sending as {role}…")
                status.Text = "Delivery was unconfirmed. Check sent mail before retrying.";
        }
        finally
        {
            send.IsEnabled = true;
            recipientBox.IsEnabled = messageBox.IsEnabled = attachmentBox.IsEnabled = meatBox.IsEnabled = true;
        }
    }

    private void SetKoLmailNavigation(int page, bool hasNextPage)
    {
        _koLmailPage = page;
        if (this.FindControl<Button>("KoLmailPrevious") is { } previous) previous.IsEnabled = page > 1;
        if (this.FindControl<Button>("KoLmailNext") is { } next) next.IsEnabled = hasNextPage;
    }
}

/// <summary>
/// One KoLmail row as the list shows it (the bindings of the 0.4 Core record are kept). Built from the library's
/// <see cref="MailEntry"/>. Known 0.5 gaps: the library parses KoL's date into <see cref="MailEntry.At"/> (shown
/// empty when KoL's format is not understood); the PvP folder is not supported.
/// </summary>
public sealed record KoLMailEntry(string Id, string Sender, string Date, string Text)
{
    public string? Recipient { get; init; }
    public long AttachedMeat { get; init; }
    public IReadOnlyList<InventoryItem> AttachedItems { get; init; } = Array.Empty<InventoryItem>();
    public bool HasAttachedMeat => AttachedMeat > 0;
    public bool HasAttachedItems => AttachedItems.Count > 0;
    public string AttachedMeatLabel => $"{AttachedMeat:N0} Meat";
    public string AttachedItemsLabel => AttachedItems.Count == 0
        ? string.Empty
        : string.Join(", ", AttachedItems.Select(i =>
        {
            var label = !string.IsNullOrWhiteSpace(i.Name) ? i.Name : i.Item.Id > 0 ? $"Item #{i.Item.Id}" : "Item";
            return i.Quantity > 1 ? $"{i.Quantity:N0}x {label}" : label;
        }));
    public string Correspondent => Recipient is null ? Sender : $"To {Recipient}";

    /// <summary>In the outbox the library's <see cref="MailEntry.From"/> is the recipient.</summary>
    public static KoLMailEntry From(MailEntry entry, MailFolder folder) => new(
        entry.Id,
        folder == MailFolder.Outbox ? string.Empty : entry.From,
        entry.At?.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty,
        entry.Text)
    {
        Recipient = folder == MailFolder.Outbox ? entry.From : null,
        AttachedMeat = entry.Meat,
        AttachedItems = entry.Items
    };
}
