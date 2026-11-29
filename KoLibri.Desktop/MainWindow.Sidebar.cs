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
    private KolibriSession? _adventureLogin;
    private string? _adventureLoginProblem;

    private void ShowCharpane(CharpaneState state, Status? status = null)
    {
        _charpaneView?.Show(state);
        _skillsEffectsModel?.ApplyStatus(status);
    }

    /// <summary>Reloads the pane for the selected account; never throws.</summary>
    private Task RefreshSidebarAsync(bool forceRefresh = false)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.InvokeAsync(() => RefreshSidebarAsync(forceRefresh));

        // A navigation refresh can use the fresh snapshot already being fetched for an action.
        if (!forceRefresh && _forcedSidebarRefresh is { IsCompleted: false } pending) return pending;
        var refresh = LoadSidebarAsync(forceRefresh);
        if (forceRefresh) _forcedSidebarRefresh = refresh;
        return refresh;
    }

    private async Task LoadSidebarAsync(bool forceRefresh)
    {
        var version = ++_sidebarVersion;
        var role = _selectedRole;
        KolibriSession? session = null;
        try
        {
            session = await _live.SessionAsync(role);
            var status = session is null ? null : await session.Character.GetStatusAsync(forceRefresh);
            var problem = status is not null ? null
                : await _accounts.FindAsync(role) is { SessionExpiresAt: not null } or { HasSession: true }
                    ? "The KoL session has expired. Sign in again in Settings."
                    : $"Sign in as {role} under Settings → Accounts.";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != _sidebarVersion) return;
                UpdateHeaderSession(session);
                _adventureLogin = status is null ? null : session;
                _adventureLoginProblem = problem;
                UpdateEncounterActions();
                if (status is null) ShowCharpane(CharpaneState.SignedOut(role.ToString()));
                else ShowCharpane(CharpaneState.FromStatus(status, role.ToString()), status);
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != _sidebarVersion) return;
                UpdateHeaderSession(session ?? _headerSession);
                _adventureLogin = null;
                _adventureLoginProblem = CharpaneState.DescribeError(exception);
                UpdateEncounterActions();
                ShowCharpane(CharpaneState.Failed(role.ToString(), exception));
                _log.Error($"Character pane: {CharpaneState.DescribeError(exception)}");
            });
        }
    }

    private void InvalidateAdventureLogin()
    {
        _sidebarVersion++;
        _forcedSidebarRefresh = null;
        _headerSession = null;
        if (this.FindControl<Button>("SignInButton") is { } signIn) signIn.IsVisible = false;
        _adventureLogin = null;
        _adventureLoginProblem = null;
        _skillsEffectsModel?.ApplyStatus(null);
        UpdateEncounterActions();
    }

    private void AccountSessionChanged(AccountRole role) => Dispatcher.UIThread.Post(() =>
    {
        if (role != _selectedRole || !IsVisible) return;
        InvalidateAdventureLogin();
        _ = RefreshSidebarAsync();
    });

    private void CheckAdventureLoginExpiry()
    {
        if (_headerSession?.IsExpired == true) UpdateHeaderSession(null);
        if (_adventureLogin?.IsExpired != true) return;
        _adventureLogin = null;
        _adventureLoginProblem = "The KoL session has expired. Sign in again in Settings.";
        _skillsEffectsModel?.ApplyStatus(null);
        UpdateEncounterActions();
    }

    private void UpdateHeaderSession(KolibriSession? session)
    {
        _headerSession = session is { IsExpired: false } ? session : null;
        if (this.FindControl<Button>("SignInButton") is { } signIn) signIn.IsVisible = _headerSession is null;
    }
}
