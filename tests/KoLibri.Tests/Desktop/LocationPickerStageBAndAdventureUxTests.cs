using KoLibri.Desktop;
using KoLibri.Desktop.ContextMenus;
using KoLibri.Extras;
using Xunit;

namespace KoLibri.Tests.Desktop;

/// <summary>
/// Offline tests for Location Picker Stage B (B1/B2/B3) and Adventure UX (#9/#2).
/// Zero network requests, zero user-profile reads.
/// </summary>
public sealed class LocationPickerStageBAndAdventureUxTests
{
    private static readonly Lazy<KoLmafiaCatalog> RealCatalog = new(() => new MafiaDataLoader().Load(AdventureKit.CatalogDirectory));

    private static EncounterBrowserLocationRow Row(
        string id,
        string name,
        string zone,
        int snarfblat,
        string? rootZone = null,
        int rootOrder = 1,
        bool isArchived = false,
        string? accessItem = null,
        string? description = null,
        int? recommendedStat = null)
        => new(id, name, zone, snarfblat, 1, 0, 0, description)
        {
            RootZone = rootZone ?? zone,
            RootZoneOrder = rootOrder,
            IsArchived = isArchived,
            AccessItem = accessItem,
            RecommendedStat = recommendedStat ?? EncounterBrowserViewModel.ParseRecommendedStat(description)
        };

    // ── B3: Per-account favorites & recent (RecentLimit = 10) ────────────────────

    [Fact]
    public void RecentLimitIsTen()
    {
        Assert.Equal(10, LocationPickerViewModel.RecentLimit);
    }

    [Fact]
    public void SettingsStoreRoundTripsSeparateFavoritesAndRecentPerAccount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kolibri-picker-b3-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DesktopSettingsStore(Path.Combine(dir, "settings.json"));
            var settings = new DesktopSettings();
            settings.SetFavoriteLocations(AccountRole.Main, new[] { "adventure=439:The Skeleton Store", "adventure=439:The Skeleton Store", "adventure=264:The Defiled Nook" });
            settings.SetFavoriteLocations(AccountRole.Mallbot, new[] { "adventure=15:The Spooky Forest" });
            settings.SetRecentLocations(AccountRole.Main, Enumerable.Range(1, 14).Select(i => $"adventure={i}:Main {i}"));
            settings.SetRecentLocations(AccountRole.Mallbot, new[] { "adventure=99:Mallbot Only" });
            store.Save(settings);

            var loaded = store.Load();
            Assert.Equal(new[] { "adventure=439:The Skeleton Store", "adventure=264:The Defiled Nook" }, loaded.GetFavoriteLocations(AccountRole.Main));
            Assert.Equal(new[] { "adventure=15:The Spooky Forest" }, loaded.GetFavoriteLocations(AccountRole.Mallbot));
            Assert.Equal(10, loaded.GetRecentLocations(AccountRole.Main).Count);
            Assert.Equal("adventure=1:Main 1", loaded.GetRecentLocations(AccountRole.Main)[0]);
            Assert.Equal("adventure=10:Main 10", loaded.GetRecentLocations(AccountRole.Main)[^1]);
            Assert.Equal(new[] { "adventure=99:Mallbot Only" }, loaded.GetRecentLocations(AccountRole.Mallbot));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void LegacyListsMigrateToDefaultAccountOrFallbackToMainWithoutLeakingToOtherAccount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kolibri-picker-mig-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var store = new DesktopSettingsStore(Path.Combine(dir, "settings.json"));

            // No DefaultAccount -> fallback to Main; Mallbot starts empty.
            File.WriteAllText(store.Path, """
            {
              "favoriteLocations": ["adventure=439:The Skeleton Store"],
              "recentLocations": ["adventure=264:The Defiled Nook", "adventure=15:The Spooky Forest"]
            }
            """);
            var fallback = store.Load();
            Assert.Equal(new[] { "adventure=439:The Skeleton Store" }, fallback.GetFavoriteLocations(AccountRole.Main));
            Assert.Equal(new[] { "adventure=264:The Defiled Nook", "adventure=15:The Spooky Forest" }, fallback.GetRecentLocations(AccountRole.Main));
            Assert.Empty(fallback.GetFavoriteLocations(AccountRole.Mallbot));
            Assert.Empty(fallback.GetRecentLocations(AccountRole.Mallbot));

            // Explicit DefaultAccount = Mallbot -> migrates into Mallbot; Main starts empty.
            File.WriteAllText(store.Path, """
            {
              "defaultAccount": "Mallbot",
              "favoriteLocations": ["adventure=439:The Skeleton Store"],
              "recentLocations": ["adventure=264:The Defiled Nook"]
            }
            """);
            var mallbotDefault = store.Load();
            Assert.Equal(new[] { "adventure=439:The Skeleton Store" }, mallbotDefault.GetFavoriteLocations(AccountRole.Mallbot));
            Assert.Equal(new[] { "adventure=264:The Defiled Nook" }, mallbotDefault.GetRecentLocations(AccountRole.Mallbot));
            Assert.Empty(mallbotDefault.GetFavoriteLocations(AccountRole.Main));
            Assert.Empty(mallbotDefault.GetRecentLocations(AccountRole.Main));

            // When per-account maps already exist (even empty), legacy arrays are not re-migrated.
            File.WriteAllText(store.Path, """
            {
              "favoriteLocations": ["adventure=439:The Skeleton Store"],
              "recentLocations": ["adventure=264:The Defiled Nook"],
              "favoriteLocationsByAccount": {},
              "recentLocationsByAccount": { "Mallbot": ["adventure=15:The Spooky Forest"] }
            }
            """);
            var alreadyMigrated = store.Load();
            Assert.Empty(alreadyMigrated.GetFavoriteLocations(AccountRole.Main));
            Assert.Empty(alreadyMigrated.GetRecentLocations(AccountRole.Main));
            Assert.Equal(new[] { "adventure=15:The Spooky Forest" }, alreadyMigrated.GetRecentLocations(AccountRole.Mallbot));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void SetAccountListsReplacesListsAndRebuildsWithoutRaisingListsChanged()
    {
        var a = Row("adventure=1:Alpha", "Alpha", "Town", 1);
        var b = Row("adventure=2:Beta", "Beta", "Town", 2);
        var c = Row("adventure=3:Gamma", "Gamma", "Town", 3);
        var picker = new LocationPickerViewModel(new[] { a, b, c }, favorites: new[] { a.LocationId }, recent: new[] { b.LocationId });

        var changedCount = 0;
        picker.ListsChanged += (_, _) => changedCount++;

        picker.SetAccountLists(favorites: new[] { c.LocationId, "unknown" }, recent: new[] { a.LocationId });

        Assert.Equal(0, changedCount);
        Assert.Equal(new[] { c.LocationId }, picker.Favorites);
        Assert.Equal(new[] { a.LocationId }, picker.Recent);
        Assert.Contains(picker.Entries, e => e.Section == LocationPickerViewModel.FavoritesSection && e.Location == c);
        Assert.DoesNotContain(picker.Entries, e => e.Section == LocationPickerViewModel.FavoritesSection && e.Location == a);
    }

    // ── B1: Requires access item section + inventory matching ────────────────────

    [Fact]
    public void RequiresAccessSectionBundlesAccessItemLocationsAfterRegularZonesAndBeforeArchive()
    {
        var regular = Row("adventure=15:The Spooky Forest", "The Spooky Forest", "Woods", 15, rootZone: "Distant Woods", rootOrder: 1);
        var speakeasy = Row("adventure=401:An Unusually Quiet Barroom Brawl", "An Unusually Quiet Barroom Brawl", "Speakeasy", 401, rootZone: "Seaside Town", rootOrder: 0, accessItem: "deed to Oliver's Place");
        var grimstone = Row("adventure=373:The Singing Tree", "The Singing Tree", "Grimstone", 373, rootZone: "Distant Woods", rootOrder: 1, accessItem: "grimstone mask");
        var archivedAccess = Row("adventure=900:Old Event", "Old Event", "Old", 900, rootZone: "Removed", rootOrder: 99, isArchived: true, accessItem: "old key");

        var picker = new LocationPickerViewModel(new[] { regular, speakeasy, grimstone, archivedAccess });

        // Default view: regular zones first, then Requires access item (collapsed), Archive hidden.
        Assert.Equal(new[] { "Distant Woods", LocationPickerViewModel.RequiresAccessSection },
            picker.Entries.Select(e => e.Section));
        Assert.All(picker.Entries, e => Assert.True(e.IsHeader && !e.IsExpanded));

        // ShowAll exposes Archive strictly after RequiresAccessSection.
        picker.ShowAllLocations = true;
        Assert.Equal(new[] { "Distant Woods", LocationPickerViewModel.RequiresAccessSection, LocationPickerViewModel.ArchiveSection },
            picker.Entries.Select(e => e.Section));

        // Expand RequiresAccessSection: contains both non-archived access-item locations, never archived ones.
        Assert.True(picker.ToggleZone(LocationPickerViewModel.RequiresAccessSection, expand: true));
        var gatedEntries = picker.Entries.Where(e => e.IsLocation && e.Section == LocationPickerViewModel.RequiresAccessSection).ToArray();
        Assert.Equal(2, gatedEntries.Length);
        Assert.Equal(new[] { grimstone, speakeasy }, gatedEntries.Select(e => e.Location)); // alphabetical by Zone: Grimstone < Speakeasy
        // Inventory not loaded yet: neutral "Access:" text, never a false "Requires".
        Assert.All(gatedEntries, e => Assert.Contains("· Access: ", e.Detail));
        Assert.All(gatedEntries, e => Assert.DoesNotContain("Requires", e.Detail));

        // Inventory matching sorts owned items to the top ("· Has ...") WITHOUT hiding unowned ones ("· Requires ...").
        picker.SetOwnedInventoryItems(new[] { "DEED TO OLIVER'S PLACE" });
        gatedEntries = picker.Entries.Where(e => e.IsLocation && e.Section == LocationPickerViewModel.RequiresAccessSection).ToArray();
        Assert.Equal(new[] { speakeasy, grimstone }, gatedEntries.Select(e => e.Location));
        Assert.Contains("· Has deed to Oliver's Place", gatedEntries[0].Detail);
        Assert.Contains("· Requires grimstone mask", gatedEntries[1].Detail);

        // A loaded but empty inventory: nothing owned -> "· Requires ..." (permanent unlocks stay visible).
        picker.SetOwnedInventoryItems(Array.Empty<string>());
        gatedEntries = picker.Entries.Where(e => e.IsLocation && e.Section == LocationPickerViewModel.RequiresAccessSection).ToArray();
        Assert.Equal(new[] { grimstone, speakeasy }, gatedEntries.Select(e => e.Location));
        Assert.Contains("· Requires deed to Oliver's Place", gatedEntries[1].Detail);

        // Clearing back to "not loaded" restores the neutral text.
        picker.SetOwnedInventoryItems(null);
        gatedEntries = picker.Entries.Where(e => e.IsLocation && e.Section == LocationPickerViewModel.RequiresAccessSection).ToArray();
        Assert.Equal(new[] { grimstone, speakeasy }, gatedEntries.Select(e => e.Location));
        Assert.Contains("· Access: deed to Oliver's Place", gatedEntries[1].Detail);
    }

    [Fact]
    public void PseudoAccessItemsFromZonesAreNotTreatedAsInventoryAccessItems()
    {
        var locations = AdventureKit.Browser().Locations;
        var catalog = RealCatalog.Value;
        var itemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in catalog.Items)
        {
            itemNames.Add(item.Name);
            itemNames.Add(System.Net.WebUtility.HtmlDecode(item.Name));
        }

        // Every remaining access item is a real catalog item.
        Assert.All(locations.Where(r => !string.IsNullOrWhiteSpace(r.AccessItem)),
            r => Assert.Contains(r.AccessItem!, itemNames));

        // Pseudo access items (paths, events, effects) from zones.jsonl are dropped, real ones kept.
        var pseudo = new[] { "Bugbear Invasion", "Grey Goo", "KOLHS", "Kingdom of Exploathing", "A Shrunken Adventurer am I" };
        Assert.DoesNotContain(locations, r => r.AccessItem is not null && pseudo.Contains(r.AccessItem, StringComparer.OrdinalIgnoreCase));
        var zonePseudo = catalog.Zones.Where(z => pseudo.Contains(z.AccessItem ?? "", StringComparer.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(zonePseudo);
        Assert.Contains(locations, r => string.Equals(r.AccessItem, "deed to Oliver's Place", StringComparison.OrdinalIgnoreCase));
    }

    // ── B2: Recommended stat parsing & main stat warning ─────────────────────────

    [Fact]
    public void RecommendedStatParsesPositiveStatFromCatalogAndIgnoresZero()
    {
        Assert.Equal(250, EncounterBrowserViewModel.ParseRecommendedStat("DiffLevel: mid Env: underground Stat: 250"));
        Assert.Null(EncounterBrowserViewModel.ParseRecommendedStat("DiffLevel: none Env: none Stat: 0"));
        Assert.Null(EncounterBrowserViewModel.ParseRecommendedStat("DiffLevel: low Env: indoor"));
        Assert.Null(EncounterBrowserViewModel.ParseRecommendedStat(null));

        var locations = AdventureKit.Browser().Locations;
        var sewer = Assert.Single(locations, r => r.Snarfblat == 166);
        Assert.Equal(250, sewer.RecommendedStat);
        var gym = Assert.Single(locations, r => r.LocationId == "clan_gym=MUSCLE:Pump Up Muscle");
        Assert.Null(gym.RecommendedStat);
    }

    [Fact]
    public void HighStatWarningShowsHintAndTooltipWithoutLockingOrBlockingSelection()
    {
        var sewer = Row("adventure=166:A Maze of Sewer Tunnels", "A Maze of Sewer Tunnels", "Hobopolis", 166,
            description: "DiffLevel: mid Env: underground Stat: 250");
        var zero = Row("adventure=15:The Spooky Forest", "The Spooky Forest", "Woods", 15,
            description: "DiffLevel: low Env: outdoor Stat: 0");

        var picker = new LocationPickerViewModel(new[] { sewer, zero });
        picker.SearchText = "sewer";

        // Unknown main stat: shows "· Stat 250", no warning.
        var entry = Assert.Single(picker.Entries, e => e.IsLocation);
        Assert.Contains("· Stat 250", entry.Detail);
        Assert.DoesNotContain("⚠", entry.Detail);
        Assert.False(entry.IsHighStatWarning);
        Assert.Null(entry.Tip);
        Assert.False(entry.IsLocked);

        // Main stat below recommended: warning + tooltip, still unlocked and choosable.
        picker.SetCharacterMainStat(120);
        entry = Assert.Single(picker.Entries, e => e.IsLocation);
        Assert.Contains("· ⚠ Stat 250 (yours 120)", entry.Detail);
        Assert.True(entry.IsHighStatWarning);
        Assert.Equal("Recommended main stat is 250; your current main stat is 120.", entry.Tip);
        Assert.False(entry.IsLocked);
        Assert.Equal(1.0, entry.RowOpacity);
        Assert.Same(sewer, picker.Choose());

        // Main stat >= recommended: back to plain "· Stat 250".
        picker.SetCharacterMainStat(250);
        entry = Assert.Single(picker.Entries, e => e.IsLocation);
        Assert.Contains("· Stat 250", entry.Detail);
        Assert.DoesNotContain("⚠", entry.Detail);
        Assert.False(entry.IsHighStatWarning);
        Assert.Null(entry.Tip);

        // Explicit access lock tip takes precedence over stat warning tip.
        picker.SetCharacterMainStat(120);
        picker.SetAccess(166, accessible: false, "The sewer grate is closed.");
        entry = Assert.Single(picker.Entries, e => e.IsLocation);
        Assert.True(entry.IsLocked);
        Assert.True(entry.IsHighStatWarning);
        Assert.Equal("The sewer grate is closed.", entry.Tip);
    }

    [Fact]
    public void BuffedMainStatDerivesMaximumBuffedStat()
    {
        Assert.Null(MainWindow.BuffedMainStatOf(null));
        var status = new Status("Tester", 10, 1000, 40, DateTimeOffset.UtcNow)
        {
            Muscle = new StatValue(140, 120),
            Mysticality = new StatValue(215, 180),
            Moxie = new StatValue(190, 150)
        };
        Assert.Equal(215, MainWindow.BuffedMainStatOf(status));
    }

    // ── #9: Adventure stop-item name search & suggestions ────────────────────────

    [Fact]
    public void TryParseItemResolvesIdsSuggestionsExactUniqueAndReportsAmbiguousOrUnknown()
    {
        var catalog = RealCatalog.Value;

        // Blank -> valid, null itemId
        Assert.True(AdventureJob.TryParseItem("   ", out var itemId, out var error, catalog));
        Assert.Null(itemId);
        Assert.Null(error);

        // Numeric positive ID
        Assert.True(AdventureJob.TryParseItem("24", out itemId, out error, catalog));
        Assert.Equal("24", itemId);
        Assert.Null(error);

        // Non-positive numeric ID -> invalid
        Assert.False(AdventureJob.TryParseItem("0", out _, out error, catalog));
        Assert.NotNull(error);
        Assert.False(AdventureJob.TryParseItem("-5", out _, out error, catalog));
        Assert.NotNull(error);

        // Raw IDs must exist in a loaded catalog (without a catalog every positive ID stays valid).
        Assert.False(AdventureJob.TryParseItem("999999", out _, out error, catalog));
        Assert.Contains("#999999", error);
        Assert.True(AdventureJob.TryParseItem("999999", out itemId, out error));
        Assert.Equal("999999", itemId);
        Assert.True(AdventureJob.TryParseItem("Whatever (#999999)", out itemId, out error));
        Assert.Equal("999999", itemId);

        // Real item names may end in "(#1)": the exact name wins over the ID suffix.
        Assert.True(AdventureJob.TryParseItem("Steam Card: Dungeon Fist (#1)", out itemId, out error, catalog));
        Assert.Equal("7406", itemId);
        Assert.Null(error);

        // Name and ID of "Name (#ID)" must agree.
        Assert.False(AdventureJob.TryParseItem("fire flower (#471)", out _, out error, catalog));
        Assert.Contains("#471", error);
        Assert.Contains("hot wing", error);

        // Autocomplete format "Name (#ID)"
        Assert.True(AdventureJob.TryParseItem("hot wing (#471)", out itemId, out error, catalog));
        Assert.Equal("471", itemId);
        Assert.Null(error);
        Assert.False(AdventureJob.TryParseItem("No Such Item (#9999999)", out _, out error, catalog));
        Assert.Contains("#9999999", error);

        // Exact case-insensitive name (and HTML-decoded name)
        Assert.True(AdventureJob.TryParseItem("HOT WING", out itemId, out error, catalog));
        Assert.Equal("471", itemId);
        Assert.Null(error);
        Assert.True(AdventureJob.TryParseItem("jabañero pepper", out itemId, out error, catalog));
        Assert.Equal("55", itemId);
        Assert.Null(error);

        // Unique substring match
        Assert.True(AdventureJob.TryParseItem("deed to Oliver's Pla", out itemId, out error, catalog));
        Assert.NotNull(itemId);
        Assert.Null(error);

        // Ambiguous exact name ("fire flower" -> #2426, #10462)
        Assert.False(AdventureJob.TryParseItem("fire flower", out _, out error, catalog));
        Assert.Contains("#2426", error);
        Assert.Contains("#10462", error);

        // Ambiguous partial match
        Assert.False(AdventureJob.TryParseItem("potion of", out _, out error, catalog));
        Assert.Contains("Multiple items match", error);

        // Unknown name
        Assert.False(AdventureJob.TryParseItem("definitely-not-a-kol-item-xyz", out _, out error, catalog));
        Assert.Contains("No item matches", error);

        // TryCreate integrates with catalog
        var job = AdventureJob.TryCreate(12, "hot wing", 30, 20, out error, catalog);
        Assert.Null(error);
        Assert.Equal(new AdventureJob(12, "471", 30, 20), job);

        // Suggestions return "Name (#ID)" entries
        var suggestions = AdventureJob.SuggestItems("fire flower", catalog);
        Assert.Contains("fire flower (#2426)", suggestions);
        Assert.Contains("fire flower (#10462)", suggestions);
        Assert.Empty(AdventureJob.SuggestItems("fire flower (#2426)", catalog));
    }

    // ── #2: Special route start-button tooltip ───────────────────────────────────

    [Fact]
    public void SpecialRouteProducesSpecialRouteMessageInsteadOfSelectLocation()
    {
        var special = Row("clan_gym=MUSCLE:Pump Up Muscle", "Pump Up Muscle", "Gyms", snarfblat: 0);
        var tipWhenReady = MainWindow.ResolveStartProblem(special, loginProblem: null, hasPane: true, isIdle: true, hasActiveSession: false);
        var tipWhenSignedOut = MainWindow.ResolveStartProblem(special, loginProblem: "Sign in as Main under Settings → Accounts.", hasPane: true, isIdle: true, hasActiveSession: false);

        Assert.Equal(MainWindow.SpecialRouteMessage, tipWhenReady);
        Assert.Equal(MainWindow.SpecialRouteMessage, tipWhenSignedOut);
        Assert.NotEqual("Select an adventure location.", tipWhenReady);

        var tipWhenNothingSelected = MainWindow.ResolveStartProblem(null, loginProblem: null, hasPane: true, isIdle: true, hasActiveSession: false);
        Assert.Equal("Select an adventure location.", tipWhenNothingSelected);
    }

    // ── Pass 2 regressions ───────────────────────────────────────────────────────

    [Fact]
    public void UndefinedDefaultAccountMigratesLegacyListsToMain()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kolibri-picker-enum-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var store = new DesktopSettingsStore(Path.Combine(dir, "settings.json"));
            File.WriteAllText(store.Path, """
            {
              "defaultAccount": "99",
              "favoriteLocations": ["adventure=439:The Skeleton Store"]
            }
            """);
            var loaded = store.Load();
            Assert.Equal(new[] { "adventure=439:The Skeleton Store" }, loaded.GetFavoriteLocations(AccountRole.Main));
            Assert.Empty(loaded.GetFavoriteLocations(AccountRole.Mallbot));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void MainStatNeverRegressesToAnOlderStatusAndAccessCallbacksAreContextBound()
    {
        var t0 = DateTimeOffset.UtcNow;
        Assert.True(MainWindow.ShouldApplyMainStat(null, t0));
        Assert.True(MainWindow.ShouldApplyMainStat(t0, t0.AddSeconds(1)));
        Assert.True(MainWindow.ShouldApplyMainStat(t0, t0));
        Assert.False(MainWindow.ShouldApplyMainStat(t0, t0.AddSeconds(-1)));

        Assert.False(MainWindow.IsCurrentAccessContext(AccountRole.Main, AccountRole.Mallbot, null, null));
    }

    [Fact]
    public void LocationMenuRunItemMarksBatchRunWhileAdventureHereDoesNot()
    {
        var seen = new List<(bool Batch, int Turns)>();
        // The host is only used by the copy/wiki entries, which this test never invokes.
        var menu = new KoLibri.Desktop.ContextMenus.LocationContextMenu(
            null!, (target, turns) => seen.Add((target.IsBatchRun, turns)));
        var items = menu.Build(new KoLibri.Desktop.ContextMenus.LocationMenuTarget("adventure=15:The Spooky Forest", "The Spooky Forest", null, 1, "24"));
        items[0].Handler!();
        items[1].Handler!();
        Assert.Equal(new[] { (false, 1), (true, 1) }, seen);
    }
}
