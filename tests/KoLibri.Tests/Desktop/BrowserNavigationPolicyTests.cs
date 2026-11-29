using KoLibri.Desktop;
using Xunit;

namespace KoLibri.Tests.Desktop;

/// <summary>The in-app browser stays on the relay origin; the address bar never shows the token (moved from the Core relay tests).</summary>
public sealed class BrowserNavigationPolicyTests
{
    [Theory]
    [InlineData("http://127.0.0.1:9/main.php", BrowserNavigationDecision.Allow)]
    [InlineData("http://127.0.0.1:10/main.php", BrowserNavigationDecision.AskExternal)]
    [InlineData("https://www.kingdomofloathing.com/", BrowserNavigationDecision.AskExternal)]
    [InlineData("javascript:alert(1)", BrowserNavigationDecision.Block)]
    [InlineData("file:///etc/passwd", BrowserNavigationDecision.Block)]
    [InlineData("about:blank", BrowserNavigationDecision.Allow)]
    public void Navigation_policy_pins_the_view_to_the_relay_origin(string url, BrowserNavigationDecision expected)
        => Assert.Equal(expected, BrowserNavigationPolicy.Decide("http://127.0.0.1:9", url));

    [Fact]
    public void Address_bar_shows_paths_only_and_accepts_only_relay_paths()
    {
        const string o = "http://127.0.0.1:9";
        Assert.Equal("/", BrowserNavigationPolicy.DisplayPath(o, o + "/__kolibri/enter?t=SECRET&next=%2Fmain.php"));
        Assert.Equal("/a.php?pwd=…&action=x", BrowserNavigationPolicy.DisplayPath(o, o + "/a.php?pwd=abc&action=x"));
        Assert.Equal("/inventory.php", BrowserNavigationPolicy.DisplayPath(o, o + "/game.php?__kolibri_mainpane=%2Finventory.php"));
        Assert.Equal("/inventory.php?which=2&pwd=…",
            BrowserNavigationPolicy.DisplayPath(o, o + "/game.php?__kolibri_mainpane=%2Finventory.php%3Fwhich%3D2%26pwd%3Dsecret"));
        Assert.Equal("/game.php?__kolibri_mainpane=…",
            BrowserNavigationPolicy.DisplayPath(o, o + "/game.php?__kolibri_mainpane=javascript%3Ax"));
        Assert.Equal("", BrowserNavigationPolicy.DisplayPath(o, "https://example.com/"));
        Assert.Equal("/adventure.php?snarfblat=1", BrowserNavigationPolicy.ResolveTyped(o, "adventure.php?snarfblat=1"));
        Assert.Equal("/main.php", BrowserNavigationPolicy.ResolveTyped(o, o + "/main.php"));
        Assert.Null(BrowserNavigationPolicy.ResolveTyped(o, "https://example.com/x"));
        Assert.Null(BrowserNavigationPolicy.ResolveTyped(o, "//example.com"));
        Assert.Null(BrowserNavigationPolicy.ResolveTyped(o, "/__kolibri/enter?t=x"));
        Assert.Null(BrowserNavigationPolicy.ResolveTyped(o, "/../x"));
    }

    [Theory]
    [InlineData("/main.php", true)]
    [InlineData("/adventure.php?snarfblat=113", true)]
    [InlineData("/campground.php", true)]
    [InlineData("/inventory.php?which=2", true)]
    [InlineData("/mall.php?q=100%&s=hot%20wing&raw=%250d", true)]
    [InlineData("//evil/x", false)]
    [InlineData("/\\evil", false)]
    [InlineData("https://evil/x", false)]
    [InlineData("javascript:x", false)]
    [InlineData("main.php", false)]
    [InlineData("", false)]
    [InlineData("/a\"b", false)]
    [InlineData("/a'b", false)]
    [InlineData("/a<b", false)]
    [InlineData("/a>b", false)]
    [InlineData("/a`b", false)]
    [InlineData("/a b", false)]
    [InlineData("/a%0d%0ab", false)]
    [InlineData("/a%00", false)]
    [InlineData("/ä", false)]
    [InlineData("/__kolibri/enter", false)]
    [InlineData("/__kolibri", false)]
    [InlineData("/./game.php", false)]
    [InlineData("/../game.php", false)]
    [InlineData("/foo/../__kolibri/enter", false)]
    [InlineData("/foo/.", false)]
    [InlineData("/foo/..", false)]
    [InlineData("/.", false)]
    [InlineData("/..", false)]
    [InlineData("/%2e/game.php", false)]
    [InlineData("/%67ame.php", false)]
    [InlineData("/game.php", false)]
    [InlineData("/GAME.PHP?x=1", false)]
    public void IsValidMainpaneTarget_matches_strict_relay_rules(string value, bool expected)
        => Assert.Equal(expected, BrowserNavigationPolicy.IsValidMainpaneTarget(value));

    [Fact]
    public void FramesetPath_and_MainpaneScript_encode_safely_without_token()
    {
        Assert.Equal("/game.php", BrowserNavigationPolicy.FramesetPath("/game.php"));
        Assert.Equal("/game.php?__kolibri_mainpane=%2Finventory.php%3Fwhich%3D2",
            BrowserNavigationPolicy.FramesetPath("/inventory.php?which=2"));
        Assert.Throws<ArgumentException>(() => BrowserNavigationPolicy.FramesetPath("//evil/x"));

        var script = BrowserNavigationPolicy.MainpaneScript("/adventure.php?snarfblat=113");
        Assert.Contains("window.frames['mainpane']", script);
        Assert.Contains("location.href='/game.php?__kolibri_mainpane='", script);
        Assert.Contains("\"/adventure.php?snarfblat=113\"", script);
        Assert.DoesNotContain("__kolibri/enter", script);
        Assert.Throws<ArgumentException>(() => BrowserNavigationPolicy.MainpaneScript("/game.php"));
    }

    [Fact]
    public void BrowserAddressState_redacts_js_navigation_and_preserves_target_across_fallback_and_system_browser()
    {
        const string origin = "http://127.0.0.1:9";
        var state = new BrowserAddressState();

        // JS fast-path with secret query parameter: address & status text redacted, system browser keeps full target
        var shownJs = state.RecordMainpaneNavigation("/a.php?pwd=SECRET123&action=x");
        Assert.Equal("/a.php?pwd=…&action=x", shownJs);
        Assert.Equal("/a.php?pwd=…&action=x", state.AddressText);
        Assert.DoesNotContain("SECRET123", state.AddressText);
        Assert.Equal(
            BrowserNavigationPolicy.FramesetPath("/a.php?pwd=SECRET123&action=x"),
            state.ResolveSystemBrowserTarget(origin, state.AddressText));

        // JS fallback full-frameset reload (/game.php?__kolibri_mainpane=/inventory.php):
        // entry redirect + completed frameset URL must keep "/inventory.php" and system-browser target!
        var shownFallback = state.RecordMainpaneNavigation("/inventory.php");
        Assert.Equal("/inventory.php", shownFallback);
        Assert.Equal("/inventory.php", state.OnNavigationCompleted(origin, origin + "/__kolibri/enter?t=TOK&next=%2Fgame.php%3F__kolibri_mainpane%3D%252Finventory.php"));
        Assert.Equal("/inventory.php", state.OnNavigationCompleted(origin, origin + "/game.php?__kolibri_mainpane=%2Finventory.php"));
        Assert.Equal("/inventory.php", state.AddressText);
        Assert.Equal("/game.php?__kolibri_mainpane=%2Finventory.php", state.ResolveSystemBrowserTarget(origin, state.AddressText));

        // Detaching the webview (e.g. engine failure) still preserves the current mainpane target for system browser
        state.ClearCompletedUrl();
        Assert.Equal("/game.php?__kolibri_mainpane=%2Finventory.php", state.ResolveSystemBrowserTarget(origin, state.AddressText));

        // Navigating to /game.php resets mainpane override back to bare /game.php
        Assert.Equal("/game.php", state.RecordMainpaneNavigation("/game.php"));
        Assert.Equal("/game.php", state.ResolveSystemBrowserTarget(origin, state.AddressText));
    }
}
