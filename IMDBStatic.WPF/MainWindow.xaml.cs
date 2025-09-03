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
        private const int SuggestDebounceMs = 300;
        private string _lastShownText = string.Empty;
        private bool _dbConfigured;
        private readonly Dictionary<string, ImdbEpisode> _episodeIndex = new(StringComparer.OrdinalIgnoreCase);
        private ImdbTitleInfo? _currentSeries;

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
                    IMDB.SetEpisodeLoadingMode(EpisodeLoadingMode.Lazy);
                    _dbConfigured = true;
                }
                catch { }
            }
        }

        private void QueryCombo_KeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right || Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
                return;
            var current = QueryCombo.Text;
            if (current == _lastShownText) return;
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
                await Task.Delay(SuggestDebounceMs, ct);
                var liveText = await Dispatcher.InvokeAsync(() => QueryCombo.Text);
                if (!string.Equals(originalText, liveText, StringComparison.Ordinal)) return;

                TryConfigureDatabase();
                if (!_dbConfigured) return;

                await Dispatcher.InvokeAsync(() => { StatusText.Text = "Searching..."; SearchProgress.Visibility = Visibility.Visible; });

                List<string> displayResults = new();

                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (originalText.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IMDB.TryGet(originalText, out var info) && !info.IsMissing)
                        {
                            displayResults.Add(BuildDisplay(info));
                        }
                        else
                        {
                            displayResults.Add(originalText);
                        }
                        return;
                    }
                    IReadOnlyList<string> tconsts;
                    try { tconsts = IMDB.SearchTitlesPaged(originalText, 0, 80); }
                    catch { return; }
                    if (tconsts.Count == 0) return;
                    IMDB.Preload(tconsts);
                    foreach (var tc in tconsts)
                    {
                        if (!IMDB.TryGet(tc, out var info) || info.IsMissing) continue;
                        displayResults.Add(BuildDisplay(info));
                        if (displayResults.Count >= 25) break;
                    }
                }, ct);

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
            finally
            {
                await Dispatcher.InvokeAsync(() => { StatusText.Text = "Idle"; SearchProgress.Visibility = Visibility.Collapsed; });
            }
        }

        private static bool IsSeries(ImdbTitleInfo info) => info.TitleType is string tt && (tt.Equals("tvSeries", StringComparison.OrdinalIgnoreCase) || tt.Equals("tvMiniSeries", StringComparison.OrdinalIgnoreCase));
        private static string BuildDisplay(ImdbTitleInfo info)
        {
            var title = info.PrimaryTitle ?? info.OriginalTitle ?? info.TConst;
            return $"{title} [{info.TConst}]";
        }

        private async void ListEpisodesButton_Click(object sender, RoutedEventArgs e)
        {
            QueryCombo.IsEnabled = false;
            ListEpisodesButton.IsEnabled = false;
            StatusText.Text = "Loading...";
            SearchProgress.Visibility = Visibility.Visible;
            _suggestCts?.Cancel();
            try
            {
                LogList.Items.Clear();
                _episodeIndex.Clear();
                _currentSeries = null;
                MoviePanel.Visibility = Visibility.Collapsed;
                ActorsList.Items.Clear();
                MovieInfoText.Text = string.Empty;

                TryConfigureDatabase();
                if (!_dbConfigured) { Log("Database not found."); return; }
                var raw = QueryCombo.Text.Trim();
                if (string.IsNullOrWhiteSpace(raw)) { Log("Enter title."); return; }
                string? tconst = ExtractTConst(raw);

                if (tconst == null)
                {
                    var found = IMDB.SearchTitlesPaged(raw, 0, 40);
                    if (found.Count > 0)
                    {
                        foreach (var c in found)
                        {
                            if (IMDB.TryGet(c, out var info) && !info.IsMissing) { tconst = c; break; }
                        }
                    }
                }
                if (tconst == null) { Log("Title not found."); return; }
                Log($"tconst: {tconst}");

                var infoObj = IMDB.Get(tconst);

                if (IsSeries(infoObj))
                {
                    infoObj = IMDB.EnsurePrincipals(tconst); // load principals for series-level info
                    ShowTitleInfo(infoObj); // show series info while episodes load
                    _currentSeries = infoObj = IMDB.EnsureEpisodes(tconst);
                    Log("Detected series; listing episodes (click an episode to view details)...");
                    if (infoObj.Episodes.Count == 0)
                    {
                        Log("No episodes found.");
                        return;
                    }
                    int count = 0;
                    foreach (var ep in infoObj.Episodes)
                    {
                        var season = ParseInt(ep.SeasonNumber);
                        var episode = ParseInt(ep.EpisodeNumber);
                        var epTitle = ep.Data.PrimaryTitle ?? ep.Data.OriginalTitle ?? ep.Data.TConst;
                        var line = $"S{season:00}E{episode:00} {epTitle}";
                        _episodeIndex[line] = ep;
                        Log(line);
                        count++;
                    }
                    Log($"Total episodes: {count}");
                }
                else
                {
                    infoObj = IMDB.EnsurePrincipals(tconst);
                    ShowTitleInfo(infoObj);
                }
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
                SearchProgress.Visibility = Visibility.Collapsed;
            }
        }

        private void ShowTitleInfo(ImdbTitleInfo info)
        {
            try
            {
                var title = info.PrimaryTitle ?? info.OriginalTitle ?? info.TConst;
                MovieInfoText.Text = $"Title: {title}\nType: {info.TitleType}\nRating: {info.AverageRating ?? "-"} ({info.NumVotes ?? "?"} votes)";
                ActorsList.Items.Clear();
                if (info.Principals.Count > 0)
                {
                    foreach (var p in info.Principals.Take(60))
                    {
                        var name = p.Person.PrimaryName ?? p.Person.NConst;
                        var role = string.IsNullOrWhiteSpace(p.Category) ? p.Job : p.Category;
                        ActorsList.Items.Add($"{name} - {role}");
                    }
                }
                else
                {
                    ActorsList.Items.Add("No principals loaded.");
                }
                MoviePanel.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                Log("Info render error: " + ex.Message);
            }
        }

        private async void CreateIndexesButton_Click(object sender, RoutedEventArgs e)
        {
            TryConfigureDatabase();
            if (!_dbConfigured) { Log("Database not found."); return; }
            CreateIndexesButton.IsEnabled = false;
            StatusText.Text = "Creating indexes...";
            SearchProgress.Visibility = Visibility.Visible;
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
                SearchProgress.Visibility = Visibility.Collapsed;
            }
        }

        private void LogList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_currentSeries == null) return;
            var selected = LogList.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(selected)) return;
            if (!_episodeIndex.TryGetValue(selected, out var ep)) return;
            try
            {
                var epInfo = IMDB.EnsurePrincipals(ep.Data.TConst);
                ShowTitleInfo(epInfo);
            }
            catch (Exception ex)
            {
                Log("Episode load error: " + ex.Message);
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