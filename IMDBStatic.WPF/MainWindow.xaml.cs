using Microsoft.Data.Sqlite;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace ReadIMDBdatabases.WPF
{
    public partial class MainWindow : Window
    {
        private const string DatabaseFileName = "imdb.sqlite";
        private const string DataSetFolder = @"F:\\Coding Projects\\ReadIMDBdatabases\\DataSet"; // adjust if needed
        private string DbPath => Path.Combine(DataSetFolder, DatabaseFileName);

        private readonly ObservableCollection<string> _suggestions = new();
        private CancellationTokenSource? _suggestCts;
        private const int SuggestDebounceMs = 300; // slight increase
        private string _lastShownText = string.Empty;

        public MainWindow()
        {
            InitializeComponent();
            QueryCombo.ItemsSource = _suggestions;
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
                if (!File.Exists(DbPath)) return;

                List<string> results = new();
                await Task.Run(async () =>
                {
                    using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());
                    await conn.OpenAsync(ct);
                    await using var cmd = conn.CreateCommand();
                    if (originalText.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
                    {
                        cmd.CommandText = "SELECT tconst FROM title_basics WHERE titleType='tvSeries' AND tconst LIKE @p || '%' LIMIT 25";
                        cmd.Parameters.AddWithValue("@p", originalText);
                    }
                    else
                    {
                        cmd.CommandText = @"SELECT primaryTitle || ' (' || IFNULL(startYear,'?') || '-' || IFNULL(endYear,'?') || ') [' || tconst || ']' 
                                            FROM title_basics 
                                            WHERE titleType='tvSeries' AND primaryTitle LIKE @p || '%' 
                                            ORDER BY startYear LIMIT 25";
                        cmd.Parameters.AddWithValue("@p", originalText);
                    }
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) results.Add(r.GetString(0));
                }, ct);

                // Ensure text still the same before updating UI
                liveText = await Dispatcher.InvokeAsync(() => QueryCombo.Text);
                if (!string.Equals(originalText, liveText, StringComparison.Ordinal)) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    _suggestions.Clear();
                    foreach (var s in results) _suggestions.Add(s);
                    _lastShownText = liveText;
                    QueryCombo.IsDropDownOpen = _suggestions.Count > 0;
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }

        private async void ListEpisodesButton_Click(object sender, RoutedEventArgs e)
        {
            // Disable UI & indicate busy
            QueryCombo.IsEnabled = false;
            ListEpisodesButton.IsEnabled = false;
            StatusText.Text = "Loading episodes...";
            _suggestCts?.Cancel();
            try
            {
                LogList.Items.Clear();
                if (!File.Exists(DbPath)) { Log("Database not found."); return; }
                var raw = QueryCombo.Text.Trim();
                if (string.IsNullOrWhiteSpace(raw)) { Log("Enter series."); return; }
                string? tconst = ExtractTConst(raw);

                using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());
                await conn.OpenAsync();

                if (tconst == null)
                {
                    await using var findCmd = conn.CreateCommand();
                    findCmd.CommandText = "SELECT tconst FROM title_basics WHERE titleType='tvSeries' AND primaryTitle LIKE @p || '%' ORDER BY startYear LIMIT 1";
                    findCmd.Parameters.AddWithValue("@p", raw);
                    tconst = (string?)await findCmd.ExecuteScalarAsync();
                }
                if (tconst == null) { Log("Series not found."); return; }
                Log($"Series tconst: {tconst}");

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT e.seasonNumber, e.episodeNumber, b.primaryTitle
                                         FROM title_episode e
                                         JOIN title_basics b ON b.tconst = e.tconst
                                         WHERE e.parentTconst=@p
                                         ORDER BY CAST(e.seasonNumber AS INT), CAST(e.episodeNumber AS INT)";
                    cmd.Parameters.AddWithValue("@p", tconst);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    int count = 0;
                    while (await reader.ReadAsync())
                    {
                        var season = ParseInt(reader.GetValue(0));
                        var episode = ParseInt(reader.GetValue(1));
                        var title = reader.IsDBNull(2) ? "" : reader.GetString(2);
                        Log($"S{season:00}E{episode:00} {title}");
                        count++;
                    }
                    if (count == 0) Log("No episodes found."); else Log($"Total episodes: {count}");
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
            }
        }

        private static string? ExtractTConst(string raw)
        {
            var bracketStart = raw.LastIndexOf('[');
            if (bracketStart >= 0 && raw.EndsWith(']'))
            {
                var inside = raw.Substring(bracketStart + 1, raw.Length - bracketStart - 2);
                if (inside.StartsWith("tt")) return inside;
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