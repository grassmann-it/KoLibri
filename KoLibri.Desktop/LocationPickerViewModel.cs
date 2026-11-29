using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;

namespace KoLibri.Desktop;

/// <summary>What a row of the location picker is: a section heading or a location.</summary>
public enum LocationPickerEntryKind
{
    Header,
    Location
}

/// <summary>
/// One row of the location picker. Headers open or close a section; location rows carry the catalog row
/// and secondary text with the id, zone and access information.
/// </summary>
public sealed record LocationPickerEntry(
    LocationPickerEntryKind Kind,
    string Section,
    string Label,
    string Detail,
    EncounterBrowserLocationRow? Location = null,
    bool IsFavorite = false,
    bool IsLocked = false,
    string? LockReason = null,
    bool IsExpanded = true,
    int Count = 0,
    bool IsHighStatWarning = false,
    string? StatWarningTip = null)
{
    public bool IsHeader => Kind == LocationPickerEntryKind.Header;
    public bool IsLocation => Kind == LocationPickerEntryKind.Location;
    public string Chevron => IsExpanded ? "▾" : "▸";
    public string Star => IsFavorite ? "★" : "☆";
    public string StarTip => IsFavorite ? "Remove from favorites" : "Add to favorites";
    public double RowOpacity => IsLocked ? 0.45 : 1.0;
    public string? Tip => IsLocked ? LockReason ?? "Not accessible right now" : StatWarningTip;
    public string CountText => Count.ToString(CultureInfo.InvariantCulture);

    /// <summary>"The Skeleton Store · 439": the name with the snarfblat as secondary id.</summary>
    public string AccessibleName => Location is { } l
        ? l.Snarfblat > 0 ? $"{l.DisplayName} · {l.Snarfblat}" : l.DisplayName
        : $"{Label} ({Count})";
    public string? AccessibleHelp => IsHeader && Section is not LocationPickerViewModel.FavoritesSection and not LocationPickerViewModel.RecentSection
        ? (IsExpanded ? "Expanded" : "Collapsed")
        : IsLocation ? string.Join(" ", new[] { Detail, Tip ?? StarTip }) : null;
}

/// <summary>
/// The searchable location picker of the Adventure tab, used by "Adventure once" and the auto-combat batch
/// ("Run turns"). Favorites and Recently used come first, followed by the catalog's root areas.
/// Search includes archived locations and special routes, which are hidden by default.
/// The picker never sends a request: access is shown only when it is already known (<see cref="SetAccess"/>).
/// </summary>
public sealed class LocationPickerViewModel : DesktopViewModel
{
    public const string FavoritesSection = "Favorites";
    public const string RecentSection = "Recently used";
    public const string RequiresAccessSection = "Requires access item";
    public const string ArchiveSection = "Archive & special routes";
    public const int RecentLimit = 10;
    public const int FavoriteLimit = 50;

    private readonly IReadOnlyList<EncounterBrowserLocationRow> _all;
    private readonly int _standardCount;
    private readonly Dictionary<string, EncounterBrowserLocationRow> _byId;
    private readonly List<string> _favorites;
    private readonly List<string> _recent;
    private readonly HashSet<string> _collapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Accessible, string? Reason)> _access = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Owned item names; null while the inventory is not loaded yet (unknown, not "empty").</summary>
    private HashSet<string>? _ownedInventoryItems;
    private int? _characterMainStat;
    private string _searchText = string.Empty;
    private bool _showAllLocations;
    private LocationPickerEntry? _selected;

    public LocationPickerViewModel(
        IEnumerable<EncounterBrowserLocationRow> locations,
        IEnumerable<string>? favorites = null,
        IEnumerable<string>? recent = null)
    {
        ArgumentNullException.ThrowIfNull(locations);
        _all = locations.Where(l => !string.IsNullOrWhiteSpace(l.LocationId))
            .GroupBy(l => l.LocationId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToArray();
        _standardCount = _all.Count(l => !IsHiddenByDefault(l));
        _byId = _all.ToDictionary(l => l.LocationId, StringComparer.OrdinalIgnoreCase);
        _favorites = Known(favorites).Take(FavoriteLimit).ToList();
        _recent = Known(recent).Take(RecentLimit).ToList();
        // Areas start closed; a search opens every matching section.
        _collapsed.UnionWith(_all.Select(SectionOf));
        Rebuild();
    }

    /// <summary>The flat two-level list the view shows (headers and locations).</summary>
    public ObservableCollection<LocationPickerEntry> Entries { get; } = new();

    /// <summary>Favorite location ids in the order they were starred (stored in the desktop settings).</summary>
    public IReadOnlyList<string> Favorites => _favorites;

    /// <summary>The last used location ids, newest first, at most <see cref="RecentLimit"/>.</summary>
    public IReadOnlyList<string> Recent => _recent;

    /// <summary>Raised when the favorites or the recent list changed, so the shell can save them.</summary>
    public event EventHandler? ListsChanged;

    /// <summary>Raised when a location is chosen (Enter, double-click).</summary>
    public event EventHandler<EncounterBrowserLocationRow>? LocationChosen;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? string.Empty)) return;
            Rebuild(keepSelection: false);
            // Typing highlights the best hit (name starts with the search first), so Enter right after typing chooses it.
            var words = Words(_searchText);
            Selected = Entries.Where(e => e.IsLocation)
                .Select((e, i) => (Entry: e, Index: i, Score: words.Sum(w => Score(e.Location!.DisplayName, w))))
                .OrderBy(x => x.Entry.Section == ArchiveSection)
                .ThenByDescending(x => x.Score).ThenBy(x => x.Index)
                .Select(x => x.Entry).FirstOrDefault();
        }
    }

    public bool IsSearching => !string.IsNullOrWhiteSpace(_searchText);

    public bool ShowAllLocations
    {
        get => _showAllLocations;
        set
        {
            if (SetProperty(ref _showAllLocations, value)) Rebuild();
        }
    }

    public string LocationCountText => IsSearching ? $"{MatchCount} of {_all.Count} locations"
        : $"{(ShowAllLocations ? _all.Count : _standardCount)} of {_all.Count} locations";

    /// <summary>The highlighted zone or location.</summary>
    public LocationPickerEntry? Selected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value)) return;
            OnPropertyChanged(nameof(SelectedLocation));
        }
    }

    public EncounterBrowserLocationRow? SelectedLocation => _selected?.Location;

    /// <summary>How many locations match the current search (each location counted once).</summary>
    public int MatchCount => _all.Count(l => Matches(l, _searchText));

    /// <summary>"No location matches …" while a search finds nothing, otherwise null.</summary>
    public string? EmptyMessage => IsSearching && MatchCount == 0
        ? $"No location matches \"{_searchText.Trim()}\"."
        : null;

    public EncounterBrowserLocationRow? Find(string locationId)
        => _byId.TryGetValue(locationId ?? string.Empty, out var row) ? row : null;

    public bool IsFavorite(string locationId) => _favorites.Contains(locationId, StringComparer.OrdinalIgnoreCase);

    /// <summary>Stars or un-stars a location.</summary>
    public void ToggleFavorite(string locationId)
    {
        if (!_byId.ContainsKey(locationId ?? string.Empty)) return;
        var at = _favorites.FindIndex(f => string.Equals(f, locationId, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) _favorites.RemoveAt(at);
        else if (_favorites.Count < FavoriteLimit) _favorites.Add(_byId[locationId!].LocationId);
        else return;
        Rebuild();
        ListsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Puts a location at the top of Recently used (it is called when a run starts there).</summary>
    public void MarkUsed(string locationId)
    {
        if (!_byId.TryGetValue(locationId ?? string.Empty, out var row)) return;
        _recent.RemoveAll(r => string.Equals(r, row.LocationId, StringComparison.OrdinalIgnoreCase));
        _recent.Insert(0, row.LocationId);
        if (_recent.Count > RecentLimit) _recent.RemoveRange(RecentLimit, _recent.Count - RecentLimit);
        Rebuild();
        ListsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Records an access result that is already known (from a run that checked it). Locked locations stay in
    /// the list, grayed out with the reason as tooltip. Unknown locations are shown normally.
    /// </summary>
    public void SetAccess(int snarfblat, bool accessible, string? reason = null)
    {
        var changed = false;
        foreach (var row in _all.Where(l => l.Snarfblat > 0 && l.Snarfblat == snarfblat))
        {
            _access[row.LocationId] = (accessible, reason);
            changed = true;
        }
        if (changed) Rebuild();
    }

    /// <summary>Replaces favorites and recently used locations for another account without raising <see cref="ListsChanged"/>.</summary>
    public void SetAccountLists(IEnumerable<string>? favorites, IEnumerable<string>? recent)
    {
        _favorites.Clear();
        _favorites.AddRange(Known(favorites).Take(FavoriteLimit));
        _recent.Clear();
        _recent.AddRange(Known(recent).Take(RecentLimit));
        Rebuild();
    }

    /// <summary>Updates owned inventory item names (quantity &gt; 0) to sort owned access-item locations first without hiding others.</summary>
    public void SetOwnedInventoryItems(IEnumerable<string>? ownedItemNames)
    {
        HashSet<string>? next = null;
        if (ownedItemNames is not null)
        {
            next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in ownedItemNames)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var trimmed = name.Trim();
                next.Add(trimmed);
                var decoded = WebUtility.HtmlDecode(trimmed);
                if (!string.IsNullOrWhiteSpace(decoded)) next.Add(decoded);
            }
        }
        if (next is null ? _ownedInventoryItems is null : _ownedInventoryItems is not null && _ownedInventoryItems.SetEquals(next)) return;
        _ownedInventoryItems = next;
        Rebuild();
    }

    /// <summary>Updates the active character's buffed main stat for difficulty hints (non-positive clears).</summary>
    public void SetCharacterMainStat(int? buffedMainStat)
    {
        var normalized = buffedMainStat is > 0 ? buffedMainStat : null;
        if (_characterMainStat == normalized) return;
        _characterMainStat = normalized;
        Rebuild();
    }

    /// <summary>Forgets every known access result (another account or a new ascension).</summary>
    public void ClearAccess()
    {
        if (_access.Count == 0) return;
        _access.Clear();
        Rebuild();
    }

    /// <summary>Opens or closes a zone. While searching every matching zone stays open.</summary>
    public bool ToggleZone(string section, bool? expand = null)
    {
        if (section is FavoritesSection or RecentSection || IsSearching) return false;
        var expanded = IsZoneExpanded(section);
        if (expand == expanded) return false;
        if (expanded) _collapsed.Add(section);
        else _collapsed.Remove(section);
        Rebuild();
        return true;
    }

    public bool IsZoneExpanded(string zone) => IsSearching || !_collapsed.Contains(zone);

    /// <summary>Moves the highlight between visible rows, including zone headers.</summary>
    public void Move(int delta)
    {
        if (delta == 0 || Entries.Count == 0) return;
        var at = _selected is null ? -1 : Entries.IndexOf(_selected);
        var next = at < 0
            ? (delta > 0 ? 0 : Entries.Count - 1)
            : Math.Clamp(at + Math.Sign(delta), 0, Entries.Count - 1);
        Selected = Entries[next];
    }

    /// <summary>Chooses the highlighted location: raises <see cref="LocationChosen"/>; null when nothing is highlighted.</summary>
    public EncounterBrowserLocationRow? Choose()
    {
        if (_selected?.Location is not { } row) return null;
        LocationChosen?.Invoke(this, row);
        return row;
    }

    /// <summary>Highlights a location by id (for "Adventure here" from a menu); opens its zone when needed.</summary>
    public bool Select(string locationId)
    {
        if (!_byId.TryGetValue(locationId ?? string.Empty, out var row)) return false;
        var entry = FindEntry(row.LocationId);
        if (entry is null)
        {
            if (IsSearching && !Matches(row, _searchText)) { _searchText = string.Empty; OnPropertyChanged(nameof(SearchText)); }
            if (IsHiddenByDefault(row) && !IsSearching) ShowAllLocations = true;
            _collapsed.Remove(SectionOf(row));
            Rebuild(keepSelection: false);
            entry = FindEntry(row.LocationId);
        }
        Selected = entry;
        return entry is not null;
    }

    /// <summary>
    /// Every word of the search must be part of the name, the zone or the snarfblat (case-insensitive),
    /// so "skel" finds The Skeleton Store, "cyrpt nook" The Defiled Nook, "439" the Skeleton Store.
    /// </summary>
    public static bool Matches(EncounterBrowserLocationRow row, string? search)
    {
        return Words(search).All(w =>
        {
            return row.DisplayName.Contains(w, StringComparison.OrdinalIgnoreCase)
                || ZoneOf(row).Contains(w, StringComparison.OrdinalIgnoreCase)
                || (row.RootZone?.Contains(w, StringComparison.OrdinalIgnoreCase) ?? false)
                || (row.Snarfblat > 0 && row.Snarfblat.ToString(CultureInfo.InvariantCulture).StartsWith(w, StringComparison.Ordinal));
        });
    }

    private static string[] Words(string? search)
        => (search ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.TrimStart('#')).Where(w => w.Length > 0).ToArray();

    /// <summary>3: the name (without "The ") starts with the word; 2: a word of the name does; 1: the name contains it.</summary>
    private static int Score(string name, string word)
    {
        if (SortName(name).StartsWith(word, StringComparison.OrdinalIgnoreCase)) return 3;
        if (name.Split(' ', '-', '\'').Any(part => part.StartsWith(word, StringComparison.OrdinalIgnoreCase))) return 2;
        return name.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private static string ZoneOf(EncounterBrowserLocationRow row)
        => string.IsNullOrWhiteSpace(row.Zone) ? "Other" : row.Zone;

    private static bool IsHiddenByDefault(EncounterBrowserLocationRow row) => row.IsArchived || row.Snarfblat <= 0;

    private static bool RequiresAccessItem(EncounterBrowserLocationRow row)
        => !IsHiddenByDefault(row) && !string.IsNullOrWhiteSpace(row.AccessItem);

    private bool HasAccessItem(EncounterBrowserLocationRow row)
    {
        if (string.IsNullOrWhiteSpace(row.AccessItem)) return false;
        var trimmed = row.AccessItem.Trim();
        return _ownedInventoryItems is not null
            && (_ownedInventoryItems.Contains(trimmed) || _ownedInventoryItems.Contains(WebUtility.HtmlDecode(trimmed)));
    }

    private static string SectionOf(EncounterBrowserLocationRow row)
        => IsHiddenByDefault(row) ? ArchiveSection
            : RequiresAccessItem(row) ? RequiresAccessSection
            : row.RootZone ?? ZoneOf(row);

    private IEnumerable<string> Known(IEnumerable<string>? ids)
        => (ids ?? Array.Empty<string>())
            .Where(id => id is not null && _byId.ContainsKey(id))
            .Select(id => _byId[id].LocationId)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private LocationPickerEntry? FindEntry(string locationId)
        => Entries.FirstOrDefault(e => e.IsLocation && string.Equals(e.Location!.LocationId, locationId, StringComparison.OrdinalIgnoreCase)
                                       && e.Section is not FavoritesSection and not RecentSection)
           ?? Entries.FirstOrDefault(e => e.IsLocation && string.Equals(e.Location!.LocationId, locationId, StringComparison.OrdinalIgnoreCase));

    private void Rebuild(bool keepSelection = true)
    {
        var previous = keepSelection ? _selected : null;
        var entries = new List<LocationPickerEntry>();

        void AddSection(string section, IEnumerable<EncounterBrowserLocationRow> rows, bool collapsible)
        {
            var list = rows.ToList();
            if (list.Count == 0) return;
            var expanded = !collapsible || IsZoneExpanded(section);
            entries.Add(new LocationPickerEntry(LocationPickerEntryKind.Header, section, section, string.Empty,
                IsExpanded: expanded, Count: list.Count));
            if (!expanded) return;
            foreach (var row in list)
                entries.Add(Entry(section, row));
        }

        bool InShortcutSection(EncounterBrowserLocationRow row)
            => (!IsHiddenByDefault(row) || (ShowAllLocations && !IsSearching)) && Matches(row, _searchText);

        AddSection(FavoritesSection, _favorites.Select(id => _byId[id]).Where(InShortcutSection), collapsible: false);
        AddSection(RecentSection, _recent.Select(id => _byId[id]).Where(InShortcutSection), collapsible: false);
        var matches = _all.Where(r => Matches(r, _searchText)).ToArray();
        foreach (var area in matches.Where(r => !IsHiddenByDefault(r) && !RequiresAccessItem(r))
                     .GroupBy(SectionOf, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Min(r => r.RootZoneOrder))
                     .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            AddSection(area.Key, area.OrderBy(r => SortName(r.DisplayName), StringComparer.OrdinalIgnoreCase), collapsible: true);
        AddSection(RequiresAccessSection, matches.Where(RequiresAccessItem)
            .OrderByDescending(HasAccessItem)
            .ThenBy(r => ZoneOf(r), StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => SortName(r.DisplayName), StringComparer.OrdinalIgnoreCase), collapsible: true);
        if (ShowAllLocations || IsSearching)
            AddSection(ArchiveSection, matches.Where(IsHiddenByDefault)
                .OrderBy(r => ZoneOf(r), StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => SortName(r.DisplayName), StringComparer.OrdinalIgnoreCase), collapsible: true);

        Entries.Clear();
        foreach (var entry in entries) Entries.Add(entry);

        // Restore the highlight against the rebuilt rows.
        _selected = null;
        if (previous?.Location is { } loc)
            _selected = entries.FirstOrDefault(e => e.IsLocation && e.Section == previous.Section && e.Location!.LocationId == loc.LocationId)
                        ?? entries.FirstOrDefault(e => e.IsLocation && e.Location!.LocationId == loc.LocationId)
                        ?? entries.FirstOrDefault(e => e.IsHeader && e.Section == SectionOf(loc));
        else if (previous is { IsHeader: true })
            _selected = entries.FirstOrDefault(e => e.IsHeader && e.Section == previous.Section);
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(SelectedLocation));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(MatchCount));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(LocationCountText));
    }

    private LocationPickerEntry Entry(string section, EncounterBrowserLocationRow row)
    {
        var detail = row.Snarfblat > 0 ? $"· {row.Snarfblat.ToString(CultureInfo.InvariantCulture)}" : "· Special route";
        if (!string.Equals(section, ZoneOf(row), StringComparison.OrdinalIgnoreCase)) detail += $" · {ZoneOf(row)}";
        if (row.IsArchived) detail += " · Archive";
        if (!string.IsNullOrWhiteSpace(row.AccessItem))
            detail += _ownedInventoryItems is null ? $" · Access: {row.AccessItem}"
                : HasAccessItem(row) ? $" · Has {row.AccessItem}"
                : $" · Requires {row.AccessItem}";
        var isHighStatWarning = false;
        string? statWarningTip = null;
        if (row.RecommendedStat is { } req and > 0)
        {
            if (_characterMainStat is { } mainStat && mainStat < req)
            {
                detail += $" · ⚠ Stat {req.ToString(CultureInfo.InvariantCulture)} (yours {mainStat.ToString(CultureInfo.InvariantCulture)})";
                isHighStatWarning = true;
                statWarningTip = $"Recommended main stat is {req.ToString(CultureInfo.InvariantCulture)}; your current main stat is {mainStat.ToString(CultureInfo.InvariantCulture)}.";
            }
            else
            {
                detail += $" · Stat {req.ToString(CultureInfo.InvariantCulture)}";
            }
        }
        var locked = _access.TryGetValue(row.LocationId, out var access) && !access.Accessible;
        return new LocationPickerEntry(LocationPickerEntryKind.Location, section, row.DisplayName, detail, row,
            IsFavorite: IsFavorite(row.LocationId), IsLocked: locked, LockReason: locked ? access.Reason : null,
            IsHighStatWarning: isHighStatWarning, StatWarningTip: statWarningTip);
    }

    /// <summary>"The Skeleton Store" sorts under S.</summary>
    private static string SortName(string name)
        => name.StartsWith("The ", StringComparison.OrdinalIgnoreCase) ? name[4..] : name;
}
