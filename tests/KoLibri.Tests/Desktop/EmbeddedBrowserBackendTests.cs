using KoLibri.Desktop;
using Xunit;

namespace KoLibri.Tests.Desktop;

public sealed class EmbeddedBrowserBackendTests
{
    [Fact]
    public void Linux_uses_the_own_WebKitGtk_host_and_others_WebView_Avalonia()
    {
        Assert.Contains("WebKitGTK", EmbeddedBrowserBackend.BackendName(isLinux: true));
        Assert.Contains("WebView.Avalonia", EmbeddedBrowserBackend.BackendName(isLinux: false));
    }

    [Fact]
    public void Report_names_backend_state_and_error()
    {
        Assert.Equal("Embedded browser: WebKitGTK, initialized (libwebkit2gtk-4.1.so.0, X11).",
            EmbeddedBrowserBackend.Describe("WebKitGTK", true, "libwebkit2gtk-4.1.so.0, X11"));
        var failed = EmbeddedBrowserBackend.Describe("WebKitGTK", false, "native library missing");
        Assert.Contains("NOT available: native library missing", failed);
        Assert.Contains("system browser", failed);
    }

    [Fact]
    public void WebKitGtk_prefers_4_1_and_falls_back_to_4_0()
        => Assert.Equal(["libwebkit2gtk-4.1.so.0", "libwebkit2gtk-4.0.so.37"], KoLibri.Desktop.WebKit.Candidates);

    [Fact]
    public void WebKitGtk_ChooseJsMode_prefers_evaluate_then_run_then_none()
    {
        Assert.Equal(WebKitJsMode.Evaluate, KoLibri.Desktop.WebKit.ChooseJsMode(hasEvaluate: true, hasRun: true));
        Assert.Equal(WebKitJsMode.Evaluate, KoLibri.Desktop.WebKit.ChooseJsMode(hasEvaluate: true, hasRun: false));
        Assert.Equal(WebKitJsMode.Run, KoLibri.Desktop.WebKit.ChooseJsMode(hasEvaluate: false, hasRun: true));
        Assert.Equal(WebKitJsMode.None, KoLibri.Desktop.WebKit.ChooseJsMode(hasEvaluate: false, hasRun: false));
    }

    [Fact]
    public void Shutdown_guard_only_swallows_late_DBus_cancellation()
    {
        const string lateTrace = "   at Avalonia.Threading.Dispatcher.Send(...)\n   at Tmds.DBus.Protocol.DBusConnection.Observer.Emit(Exception exception)";
        var late = new TracedCancellation(lateTrace);
        Assert.True(ShutdownGuard.IsLateDBusCancellation(late, lifetimeExiting: true));
        // The trace captured live on Linux (2026-11-27): Wait and InvokeImpl above Send.
        const string liveTrace = "   at Avalonia.Threading.DispatcherOperation.Wait(TimeSpan timeout)\n"
            + "   at Avalonia.Threading.DispatcherOperation.Wait()\n"
            + "   at Avalonia.Threading.Dispatcher.InvokeImpl(DispatcherOperation operation, CancellationToken cancellationToken, TimeSpan timeout)\n"
            + "   at Avalonia.Threading.Dispatcher.Send(SendOrPostCallback action, Object arg, Nullable`1 priority)\n"
            + "   at Avalonia.Threading.AvaloniaSynchronizationContext.Send(SendOrPostCallback d, Object state)\n"
            + "   at Tmds.DBus.Protocol.DBusConnection.Observer.Emit(Exception exception)\n"
            + "   at Tmds.DBus.Protocol.DBusConnection.Observer.Dispose(Exception exception, Boolean removeObserver)";
        Assert.True(ShutdownGuard.IsLateDBusCancellation(new TracedCancellation(liveTrace), lifetimeExiting: true));
        // While the app runs the same exception is a real error.
        Assert.False(ShutdownGuard.IsLateDBusCancellation(late, lifetimeExiting: false));
        // Other exceptions, or cancellations from elsewhere, still crash.
        Assert.False(ShutdownGuard.IsLateDBusCancellation(new InvalidOperationException("boom"), lifetimeExiting: true));
        Assert.False(ShutdownGuard.IsLateDBusCancellation(new TaskCanceledException(), lifetimeExiting: true));
        Assert.False(ShutdownGuard.IsLateDBusCancellation(new TracedOperationCancellation(lateTrace), lifetimeExiting: true));
        Assert.False(ShutdownGuard.IsLateDBusCancellation(new TracedCancellation("   at KoLibri.Desktop.Callback()\n" + lateTrace), lifetimeExiting: true));
        Assert.False(ShutdownGuard.IsLateDBusCancellation(new TracedCancellation(
            "   at Avalonia.Threading.Dispatcher.Send(...)\n   at Tmds.DBus.Protocol.Callback()"), lifetimeExiting: true));
    }

    private sealed class TracedCancellation(string trace) : TaskCanceledException
    {
        public override string StackTrace => trace;
    }

    private sealed class TracedOperationCancellation(string trace) : OperationCanceledException
    {
        public override string StackTrace => trace;
    }
}
