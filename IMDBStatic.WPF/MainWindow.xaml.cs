using Microsoft.Data.Sqlite; // kept (not strictly needed now except for potential future use)
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using IMDBStatic; // use the IMDB static API

namespace IMDBStatic.WPF
{
    public partial class MainWindow : Window
    {
        private const string DatabaseFileName = "imdb.sqlite";
        // DataSet location: use absolute folder during DEBUG for convenience, relative beside exe for RELEASE.
#if DEBUG
        private static readonly string DataSetFolder = @"F:\\Coding Projects\\IMDBStatic\\DataSet";
#else
        private static readonly string DataSetFolder = Path.Combine(AppContext.BaseDirectory, "DataSet");
#endif
        private string DbPath => Path.Combine(DataSetFolder, DatabaseFileName);

        private readonly ObservableCollection<string> _suggestions = new();
        private CancellationTokenSource? _suggestCts;
        private const int SuggestDebounceMs = 300; // slight increase
        private string _lastShownText = string.Empty;
        private bool _dbConfigured;

        public MainWindow()
        {
            InitializeComponent();
            QueryCombo.ItemsSource = _suggestions;
            TryConfigureDatabase();
        }

        private void TryConfigureDatabase()
        {
            if (_dbConfigured) return;
            if (File.Exists(DbPath))
            {
                try
                {
                    IMDB.UseDatabase(DbPath);
                    IMDB.SetEpisodeLoadingMode(EpisodeLoadingMode.Lazy); // better UX for big series
                    _dbConfigured = true;
                }
                catch { /* swallow – UI will just show no suggestions */ }
            }
        }

        private void QueryCombo_KeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right || Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
                return;
            var current = QueryCombo.Text;
            if (current == _lastShownText) return; // no change
            StartSuggestionPipeline(current);
        }

        private void StartSuggestionPipeline(string text)
        {
            _suggestCts?.Cancel();
            _suggestCts = new CancellationTokenSource();
            var token = _suggestCts.Token;
            _ = RunSuggestAsync(text, token);
        }

        private async Task RunSuggestAsync(string originalText, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(originalText) || originalText.Length < 2)
                {
                    await Dispatcher.InvokeAsync(() => { if (_suggestions.Count > 0) _suggestions.Clear(); QueryCombo.IsDropDownOpen = false; });
                    return;
                }
                await Task.Delay(SuggestDebounceMs, ct); // debounce
                // If user changed text during debounce, abort early
                var liveText = await Dispatcher.InvokeAsync(() => QueryCombo.Text);
                if (!string.Equals(originalText, liveText, StringComparison.Ordinal)) return;

                TryConfigureDatabase();
                if (!_dbConfigured) return;

                List<string> displayResults = new();

                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();

                    // If looks like tconst, just propose that (and maybe title) for speed.
                    if (originalText.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IMDB.TryGet(originalText, out var info) && !info.IsMissing)
                        {
                            if (IsSeries(info))
                            {
                                displayResults.Add(BuildDisplay(info));
                            }
                            else
                            {
                                // still show raw tconst so user can press enter
                                displayResults.Add(info.TConst);
                            }
                        }
                        else
                        {
                            displayResults.Add(originalText);
                        }
                        return;
                    }

                    // Title search -> get candidate tconsts (paged)
                    IReadOnlyList<string> tconsts;
                    try
                    {
                        tconsts = IMDB.SearchTitlesPaged(originalText, 0, 80); // grab first 80
                    }
                    catch
                    {
                        return; // swallow errors for UI responsiveness
                    }
                    if (tconsts.Count == 0) return;

                    // Preload to reduce connection churn
                    IMDB.Preload(tconsts);

                    foreach (var tc in tconsts)
                    {
                        if (!IMDB.TryGet(tc, out var info) || info.IsMissing) continue;
                        //if (!IsSeries(info)) continue; // only series in UI
                        displayResults.Add(BuildDisplay(info));
                        if (displayResults.Count >= 25) break; // limit list shown
                    }
                }, ct);

                // Ensure text still same before updating UI
                liveText = await Dispatcher.InvokeAsync(() => QueryCombo.Text);
                if (!string.Equals(originalText, liveText, StringComparison.Ordinal)) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    _suggestions.Clear();
                    foreach (var s in displayResults) _suggestions.Add(s);
                    _lastShownText = liveText;
                    QueryCombo.IsDropDownOpen = _suggestions.Count > 0;
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }

        private static bool IsSeries(ImdbTitleInfo info) => info.TitleType is string tt && (tt.Equals("tvSeries", StringComparison.OrdinalIgnoreCase) || tt.Equals("tvMiniSeries", StringComparison.OrdinalIgnoreCase));
        private static string BuildDisplay(ImdbTitleInfo info)
        {
            // We do not have years in ImdbTitleInfo; just show primary + tconst
            var title = info.PrimaryTitle ?? info.OriginalTitle ?? info.TConst;
            return $"{title} [{info.TConst}]";
        }

        private void ListEpisodesButton_Click(object sender, RoutedEventArgs e)
        {
            QueryCombo.IsEnabled = false;
            ListEpisodesButton.IsEnabled = false;
            StatusText.Text = "Loading episodes...";
            _suggestCts?.Cancel();
            try
            {
                LogList.Items.Clear();
                TryConfigureDatabase();
                if (!_dbConfigured) { Log("Database not found."); return; }
                var raw = QueryCombo.Text.Trim();
                if (string.IsNullOrWhiteSpace(raw)) { Log("Enter series."); return; }
                string? tconst = ExtractTConst(raw);

                if (tconst == null)
                {
                    // search for first matching series
                    var found = IMDB.SearchTitlesPaged(raw, 0, 40);
                    if (found.Count > 0)
                    {
                        foreach (var c in found)
                        {
                            if (IMDB.TryGet(c, out var info) && !info.IsMissing && IsSeries(info)) { tconst = c; break; }
                        }
                    }
                }
                if (tconst == null) { Log("Series not found."); return; }
                Log($"Series tconst: {tconst}");

                // Load series (lazy episodes maybe) then ensure episodes
                var series = IMDB.Get(tconst);
                series = IMDB.EnsureEpisodes(tconst);
                if (series.Episodes.Count == 0)
                {
                    Log("No episodes found.");
                    return;
                }
                int count = 0;
                foreach (var ep in series.Episodes)
                {
                    var season = ParseInt(ep.SeasonNumber);
                    var episode = ParseInt(ep.EpisodeNumber);
                    var title = ep.Data.PrimaryTitle ?? ep.Data.OriginalTitle ?? ep.Data.TConst;
                    Log($"S{season:00}E{episode:00} {title}");
                    count++;
                }
                Log($"Total episodes: {count}");
            }
            catch (Exception ex)
            {
                Log("Error: " + ex.Message);
            }
            finally
            {
                QueryCombo.IsEnabled = true;
                ListEpisodesButton.IsEnabled = true;
                StatusText.Text = "Idle";
            }
        }

        private async void CreateIndexesButton_Click(object sender, RoutedEventArgs e)
        {
            TryConfigureDatabase();
            if (!_dbConfigured) { Log("Database not found."); return; }
            CreateIndexesButton.IsEnabled = false;
            StatusText.Text = "Creating indexes...";
            try
            {
                await Task.Run(() => IMDB.CreateIndexes());
                Log("Indexes created.");
            }
            catch (Exception ex)
            {
                Log("Index creation error: " + ex.Message);
            }
            finally
            {
                CreateIndexesButton.IsEnabled = true;
                StatusText.Text = "Idle";
            }
        }

        private static string? ExtractTConst(string raw)
        {
            var bracketStart = raw.LastIndexOf('[');
            if (bracketStart >= 0 && raw.EndsWith(']'))
            {
                var inside = raw.Substring(bracketStart + 1, raw.Length - bracketStart - 2);
                if (inside.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return inside;
            }
            if (raw.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return raw;
            return null;
        }

        private static int ParseInt(object? val)
        { if (val == null) return 0; var s = val.ToString(); if (string.IsNullOrWhiteSpace(s) || s == "\\N") return 0; return int.TryParse(s, out var i) ? i : 0; }

        private void Log(string message)
        { LogList.Items.Add(message); LogList.ScrollIntoView(LogList.Items[^1]); }
    }
}