using System.Globalization;
using System.Windows.Automation;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    private StationCatalog? _stationCatalog;
    private (int Profile, int Tidal) _stationCatalogOwner;
    private StationCatalog RadioCatalog
    {
        get
        {
            var revision = (_profileRevision, _tidalRevision);
            if (_stationCatalog == null || _stationCatalogOwner != revision || !_stationCatalog.BelongsTo(_api))
            {
                _stationCatalogOwner = revision;
                _stationCatalog = new(_api);
            }
            return _stationCatalog;
        }
    }

    private async Task<(Mix Source, StationImport Result)> ReadTidalStationImport(Mix source, CancellationToken ct, TextBlock progress)
    {
        var occurrences = new List<Track>();
        var catalog = RadioCatalog;
        var full = await ReadSourceAsync(source, ct, occurrences);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(catalog, RadioCatalog)) throw new OperationCanceledException();
        if (source.Kind is ListKind.Personal or ListKind.Favorites)
        {
            await catalog.CheckAsync(occurrences, source is {Kind: ListKind.Personal, PublicPlaylist: true} ? source.Id : null, ct,
                (done, total) => progress.Text = Loc.F("SpotifyResolvingTracks", done, total));
            for (int i = 0; i < occurrences.Count; i++) occurrences[i] = catalog.ForRadio(occurrences[i]);
        }
        return (full, StationImport.FromTidal(occurrences));
    }

    private List<Track> TidalRadioSongs(IEnumerable<Track> songs) =>
        RadioSongs(songs.Select(RadioCatalog.ForRadio));

    // Called only at the end of an explicit import, never by the sync timers.
    private void ShowImportResult(string name, StationImport result, string success)
    {
        if (!result.HasSkipped)
        {
            Notify(success);
            return;
        }

        bool both = result.Unavailable.Count > 0 && result.Duplicates.Count > 0;
        var heading = GridOf("* auto");
        Text(name, 14, "Text", 600).Tip(name).Spaced(0, 0, 14).Put(heading);
        static string Number(int n) => n.ToString("N0", Loc.Culture);
        Text(Loc.F("ImportKept", Number(result.Songs.Count), Number(result.Total)), 13, "Muted", 500).Put(heading, 1);
        var view = V(heading);
        var columns = GridOf(both ? "* 32 *" : "*");
        int rows = Math.Max(result.Unavailable.Count, result.Duplicates.Count);
        var filters = new List<Action<string>>();

        void Section(string key, List<SkippedSong> songs, int column)
        {
            if (songs.Count == 0) return;
            string label = Loc.T(key);
            var header = GridOf("* auto");
            Text(label, 14, "Text", 650).Put(header);
            var count = Text(Number(songs.Count), 13, "Signal", 600).Put(header, 1);
            var area = GridOf();
            var list = new ListBox
            {
                ItemsSource = songs,
                ItemTemplate = (DataTemplate)FindResource("SkippedSongTemplate"),
                Height = 52 * Math.Min(6, rows),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            }.Put(area);
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
            VirtualizingPanel.SetIsVirtualizing(list, true);
            VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
            AutomationProperties.SetName(list, label);
            AutomationProperties.SetAutomationId(list, key);
            var empty = Text(Loc.T("NoResults"), 13, "Muted").Put(area);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Visibility = Visibility.Collapsed;
            V(header, Line().Spaced(0, 10, 0, 3), area).Put(columns, column);
            filters.Add(query =>
            {
                const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
                var compare = Loc.Culture.CompareInfo;
                var matches = query.Length == 0 ? songs : songs.Where(s =>
                    compare.IndexOf(s.Title, query, options) >= 0 ||
                    compare.IndexOf(s.Artist, query, options) >= 0).ToList();
                list.ItemsSource = matches;
                if (matches.Count > 0) list.ScrollIntoView(matches[0]);
                empty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                count.Text = query.Length == 0 ? Number(songs.Count)
                    : $"{Number(matches.Count)} / {Number(songs.Count)}";
            });
        }

        Section("ImportUnavailable", result.Unavailable, 0);
        Section("ImportDuplicates", result.Duplicates, both ? 2 : 0);
        Action? cleanup = null;
        if (rows > 6)
        {
            FilterBox(Loc.T("FindATrack"), out var input).Spaced(0, 16).Put(view);
            AutomationProperties.SetAutomationId(input, "ImportFilter");
            input.TextChanged += (_, _) =>
            {
                string query = input.Text.Trim();
                foreach (var filter in filters) filter(query);
            };
            void FindSong(object sender, KeyEventArgs e)
            {
                if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return;
                e.Handled = true;
                input.Focus();
                input.SelectAll();
            }
            Overlay.PreviewKeyDown += FindSong;
            cleanup = () => Overlay.PreviewKeyDown -= FindSong;
        }
        columns.Spaced(0, 21).Put(view);
        Modal(Loc.T("ImportSkippedSongs"), view, both ? 790 : 514, onClose: cleanup);
    }
}
