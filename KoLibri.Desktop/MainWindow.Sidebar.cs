using System.Net;
using Avalonia.Controls;
using Avalonia.Threading;

namespace KoLibri.Desktop;

/// <summary>
/// The character pane on the left, modelled on the KoL browser's frame.
/// It reads the cached status snapshot through the shared provider (the
/// Adventures page uses the same one, so a refresh costs one fetch) and is
/// refreshed after every operation. Signed out, it shows placeholders.
/// </summary>
public sealed partial class MainWindow
{
    private int _sidebarVersion;
    private Task? _forcedSidebarRefresh;
    private KolibriSession? _headerSession;
    private readonly Dictionary<AccountRole, KolibriSession> _confirmedSessions = new();
    private KolibriSession? _adventureLogin;
    private string? _adventureLoginProblem;
    private Status? _lastCharpaneStatus;

    private void ShowCharpane(CharpaneState state, Status? status = null)
    {
        _lastCharpaneStatus = status;
        _charpaneView?.Show(state);
        _skillsEffectsModel?.ApplyStatus(status);
        if (_inventory is not null)
            _inventory.ActiveEffects = status?.Effects.Where(e => e.Turns > 0).Select(e => e.Name).ToArray();
        ApplyCharacterMainStat(_selectedRole, status);
    }

    /// <summary>Reloads the pane for the selected account; never throws.</summary>
    private Task RefreshSidebarAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.InvokeAsync(() => RefreshSidebarAsync(forceRefresh, cancellationToken));
        if (_windowToken.IsCancellationRequested || cancellationToken.IsCancellationRequested) return Task.CompletedTask;

        // A navigation refresh can use the fresh snapshot already being fetched for an action.
        if (!forceRefresh && !cancellationToken.CanBeCanceled && _forcedSidebarRefresh is { IsCompleted: false } pending)
            return pending;
        var refresh = LoadSidebarAsync(forceRefresh, cancellationToken);
        if (forceRefresh) _forcedSidebarRefresh = refresh;
        return refresh;
    }

    private async Task LoadSidebarAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var version = ++_sidebarVersion;
        var role = _selectedRole;
        try
        {
            var session = await _live.SessionAsync(role, cancellationToken);
            var status = session is null ? null : await session.Character.GetStatusAsync(forceRefresh, cancellationToken);
            var problem = status is not null ? null
                : await _accounts.FindAsync(role, cancellationToken) is { SessionExpiresAt: not null } or { HasSession: true }
                    ? "The KoL session has expired. Sign in again in Settings."
                    : $"Sign in as {role} under Settings → Accounts.";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != _sidebarVersion || cancellationToken.IsCancellationRequested) return;
                UpdateHeaderSession(session);
                _adventureLogin = status is null ? null : session;
                _adventureLoginProblem = problem;
                UpdateEncounterActions();
                if (status is null) ShowCharpane(CharpaneState.SignedOut(role.ToString()));
                else ShowCharpane(CharpaneState.FromStatus(status, role.ToString()), status);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The operation ended while its final status was being read.
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != _sidebarVersion || cancellationToken.IsCancellationRequested) return;
                UpdateHeaderSession(IsTransientSidebarError(exception) ? _confirmedSessions.GetValueOrDefault(role) : null);
                _adventureLogin = null;
                _adventureLoginProblem = CharpaneState.DescribeError(exception);
                UpdateEncounterActions();
                ShowCharpane(CharpaneState.Failed(role.ToString(), exception));
                _log.Error($"Character pane: {CharpaneState.DescribeError(exception)}");
            });
        }
    }

    private static bool IsTransientSidebarError(Exception exception) => exception switch
    {
        SessionExpiredException => false,
        HttpRequestException { StatusCode: { } status } =>
            status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
        HttpRequestException or OperationCanceledException or TimeoutException or IOException => true,
        UnexpectedPageException { Page.Kind: PageKind.Maintenance or PageKind.TooFast } => true,
        KolibriException { InnerException: { } cause } => IsTransientSidebarError(cause),
        _ => false
    };

    private void InvalidateAdventureLogin()
    {
        _sidebarVersion++;
        _forcedSidebarRefresh = null;
        _headerSession = null;
        if (this.FindControl<Button>("SignInButton") is { } signIn) signIn.IsVisible = false;
        _adventureLogin = null;
        _adventureLoginProblem = null;
        _lastCharpaneStatus = null;
        _skillsEffectsModel?.ApplyStatus(null);
        if (_inventory is not null)
            _inventory.ActiveEffects = null;
        ApplyCharacterMainStat(_selectedRole, null);
        UpdateEncounterActions();
    }

    private void AccountSessionReplaced(AccountRole role, KolibriSession? session) => Dispatcher.UIThread.Post(async () =>
    {
        if (_windowToken.IsCancellationRequested) return;
        // Explicit sign-in and startup reconnect publish their live session here. Opening a saved cookie never does.
        UpdateConfirmedSession(role, session);
        if (role == _selectedRole)
        {
            InvalidateAdventureLogin();
            _ = RefreshSidebarAsync();
        }
        if (session is not null || _settingsPanel?.IsVisible != true) return;
        try
        {
            var account = await _accounts.FindAsync(role, _windowToken);
            if (!_windowToken.IsCancellationRequested) UpdateSavedAccount(role, account);
        }
        catch (OperationCanceledException) when (_windowToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _log.Error($"Could not refresh the saved {role} profile: {exception.GetType().Name}");
        }
    });

    private void CheckAdventureLoginExpiry()
    {
        if (_headerSession?.IsExpired == true) UpdateHeaderSession(null);
        foreach (var (role, session) in _confirmedSessions)
            if (session.IsExpired) UpdateConfirmedSession(role, null);
        if (_adventureLogin?.IsExpired != true) return;
        _adventureLogin = null;
        _adventureLoginProblem = "The KoL session has expired. Sign in again in Settings.";
        _lastCharpaneStatus = null;
        _skillsEffectsModel?.ApplyStatus(null);
        if (_inventory is not null)
            _inventory.ActiveEffects = null;
        ApplyCharacterMainStat(_selectedRole, null);
        UpdateEncounterActions();
    }

    private void UpdateHeaderSession(KolibriSession? session)
    {
        _headerSession = session is { IsExpired: false } ? session : null;
        UpdateConfirmedSession(_selectedRole, _headerSession);
        if (this.FindControl<Button>("SignInButton") is { } signIn) signIn.IsVisible = _headerSession is null;
    }

    private void UpdateConfirmedSession(AccountRole role, KolibriSession? session)
    {
        if (session?.IsExpired == true) session = null;
        if (_confirmedSessions.TryGetValue(role, out var previous) && !ReferenceEquals(previous, session))
        {
            previous.Events.Request -= ConfirmedSessionRequest;
            _confirmedSessions.Remove(role);
        }
        if (session is not null)
        {
            if (_confirmedSessions.TryAdd(role, session))
                session.Events.Request += ConfirmedSessionRequest;
            UpdateSavedAccount(role, session.Account);
        }
        else UpdateSettingsAccountStatus(role);
    }

    private void ConfirmedSessionRequest(object? sender, RequestEventArgs request)
    {
        if (request.Kind != PageKind.LoginRequired || DesktopAccounts.RoleOf(request.Account) is not { } role) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_windowToken.IsCancellationRequested
                || !_confirmedSessions.TryGetValue(role, out var confirmed)
                || !ReferenceEquals(confirmed.Events, sender)) return;
            // A rejected request outside the status read can leave an otherwise fresh status in the cache.
            confirmed.InvalidateAccountReads();
            if (ReferenceEquals(_headerSession, confirmed)) UpdateHeaderSession(null);
            else UpdateConfirmedSession(role, null);
        });
    }
}
