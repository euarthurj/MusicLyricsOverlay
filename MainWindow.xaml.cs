using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MusicLyricsOverlay;

public partial class MainWindow : Window
{
    private delegate bool WindowCallback(IntPtr handle, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);

    private readonly DispatcherTimer detectTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer karaokeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly HttpClient http = new();
    private string? lastTitle;
    private List<SyncedLine> syncedLines = [];
    private List<TextBlock> lineControls = [];
    private DateTime lyricsStartedAt;
    private int currentLine = -1;
    private bool autoFollow = true;

    public MainWindow()
    {
        InitializeComponent();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MusicLyricsOverlay/1.0");
        detectTimer.Tick += async (_, _) => await DetectAsync();
        karaokeTimer.Tick += (_, _) => UpdateKaraoke();
        detectTimer.Start();
        karaokeTimer.Start();
    }

    private async Task DetectAsync()
    {
        var title = FindMusicWindowTitle();
        if (title == null) return;
        var query = CleanTitle(title);
        if (query.Length < 2 || query == lastTitle) return;

        lastTitle = query;
        SongTitle.Text = query;
        SourceText.Text = title.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ? "Spotify" : "YouTube";
        LyricsText.Text = "Buscando letras...";
        StatusText.Text = "";
        try { ApplyLyrics(await FindLyricsAsync(query)); }
        catch { LyricsLines.Children.Clear(); LyricsText.Text = "Não foi possível buscar as letras agora."; LyricsLines.Children.Add(LyricsText); StatusText.Text = "Erro na busca"; }
    }

    private void ApplyLyrics(LyricsData? data)
    {
        LyricsLines.Children.Clear();
        lineControls = [];
        syncedLines = data?.Lines ?? [];
        currentLine = -1;
        lyricsStartedAt = DateTime.UtcNow;
        autoFollow = true;
        FollowButton.Content = "⏸";
        FollowButton.ToolTip = "Pausar acompanhamento automático";

        if (data == null)
        {
            LyricsText.Text = "Letras não encontradas para esta música.";
            LyricsLines.Children.Add(LyricsText);
            StatusText.Text = "";
            return;
        }

        if (syncedLines.Count == 0)
        {
            LyricsText.Text = data.PlainText ?? "Letras não encontradas para esta música.";
            LyricsLines.Children.Add(LyricsText);
            StatusText.Text = "Letras sem sincronização";
            return;
        }

        foreach (var line in syncedLines)
        {
            var control = new TextBlock { Text = line.Text, FontSize = 18, LineHeight = 28, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(6, 2, 6, 2) };
            lineControls.Add(control);
            LyricsLines.Children.Add(control);
        }
        StatusText.Text = "Karaokê ativo • ↻ reinicia a sincronização";
    }

    private void UpdateKaraoke()
    {
        if (!autoFollow || syncedLines.Count == 0 || lineControls.Count == 0) return;
        var elapsed = (DateTime.UtcNow - lyricsStartedAt).TotalSeconds;
        var next = -1;
        for (var i = 0; i < syncedLines.Count; i++) if (syncedLines[i].Seconds <= elapsed) next = i;
        if (next == currentLine) return;
        if (currentLine >= 0 && currentLine < lineControls.Count)
        {
            lineControls[currentLine].Foreground = Brushes.Gray;
            lineControls[currentLine].Background = Brushes.Transparent;
            lineControls[currentLine].FontWeight = FontWeights.Normal;
        }
        currentLine = next;
        if (currentLine >= 0)
        {
            var active = lineControls[currentLine];
            active.Foreground = Brushes.Gold;
            active.Background = new SolidColorBrush(Color.FromRgb(62, 45, 0));
            active.FontWeight = FontWeights.Bold;
            active.BringIntoView();
        }
    }

    private void ResyncClick(object sender, RoutedEventArgs e)
    {
        lyricsStartedAt = DateTime.UtcNow;
        currentLine = -1;
        StatusText.Text = "Sincronização reiniciada";
        UpdateKaraoke();
    }

    private void FollowClick(object sender, RoutedEventArgs e)
    {
        autoFollow = !autoFollow;
        FollowButton.Content = autoFollow ? "⏸" : "▶";
        FollowButton.ToolTip = autoFollow ? "Pausar acompanhamento automático" : "Retomar acompanhamento automático";
        StatusText.Text = autoFollow ? "Karaokê ativo • ↻ reinicia a sincronização" : "Acompanhamento pausado • navegação manual";
        if (autoFollow) UpdateKaraoke();
    }

    private string? FindMusicWindowTitle()
    {
        string? result = null;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            var text = new StringBuilder(1024);
            GetWindowText(handle, text, text.Capacity);
            var title = text.ToString();
            if (title.Contains("YouTube", StringComparison.OrdinalIgnoreCase) || title.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) { result = title; return false; }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private async Task<LyricsData?> FindLyricsAsync(string query)
    {
        var clean = RemoveNoise(query);
        var parts = clean.Split(" - ", 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2)
        {
            var direct = await RequestLyricsAsync("https://lrclib.net/api/get?artist_name=" + Uri.EscapeDataString(parts[0]) + "&track_name=" + Uri.EscapeDataString(parts[1]));
            if (direct != null) return direct;
        }
        var candidates = new[] { clean, query, clean.Replace(" - ", " ") }.Where(x => x.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            using var response = await http.GetAsync("https://lrclib.net/api/search?q=" + Uri.EscapeDataString(candidate));
            if (!response.IsSuccessStatusCode) continue;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            foreach (var item in document.RootElement.EnumerateArray()) { var result = ReadLyrics(item); if (result != null) return result; }
        }
        return null;
    }

    private async Task<LyricsData?> RequestLyricsAsync(string url)
    {
        using var response = await http.GetAsync(url);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return ReadLyrics(document.RootElement);
    }

    private static LyricsData? ReadLyrics(JsonElement item)
    {
        var plain = item.TryGetProperty("plainLyrics", out var p) ? p.GetString() : null;
        var synced = item.TryGetProperty("syncedLyrics", out var s) ? s.GetString() : null;
        if (string.IsNullOrWhiteSpace(plain) && string.IsNullOrWhiteSpace(synced)) return null;
        var lines = ParseSynced(synced);
        return new LyricsData(plain, lines);
    }

    private static List<SyncedLine> ParseSynced(string? value)
    {
        var result = new List<SyncedLine>();
        if (string.IsNullOrWhiteSpace(value)) return result;
        foreach (var raw in value.Split('\n'))
        {
            var match = System.Text.RegularExpressions.Regex.Match(raw, @"^\[(\d+):(\d{2})(?:\.(\d{1,3}))?\]\s*(.*)$");
            if (!match.Success) continue;
            var minutes = int.Parse(match.Groups[1].Value);
            var seconds = int.Parse(match.Groups[2].Value);
            var fraction = match.Groups[3].Success ? double.Parse("0." + match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            result.Add(new SyncedLine(minutes * 60 + seconds + fraction, match.Groups[4].Value));
        }
        return result;
    }

    private static string RemoveNoise(string value)
    {
        var clean = System.Text.RegularExpressions.Regex.Replace(value, @"\([^)]*\)|\[[^]]*\]", " ");
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"@\S+", " ");
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\b(official|video|vídeo|clipe|clip|lyrics|lyric|audio|visualizer|4k|hd|ao vivo|live)\b.*$", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(clean, @"\s+", " ").Trim(' ', '-', '|');
    }

    private static string CleanTitle(string title)
    {
        var clean = System.Text.RegularExpressions.Regex.Replace(title, @"\s+e mais \d+ páginas.*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\s+-\s+Pessoal\s+—\s+Microsoft Edge.*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\s+-\s+Microsoft Edge.*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        clean = clean.Replace(" - YouTube", "", StringComparison.OrdinalIgnoreCase).Replace(" | Spotify", "", StringComparison.OrdinalIgnoreCase).Trim();
        // YouTube frequently appends the channel after a pipe, e.g. "| Napalm Records".
        if (clean.Contains("YouTube", StringComparison.OrdinalIgnoreCase)) clean = clean.Split(" | ", 2, StringSplitOptions.TrimEntries)[0];
        else if (clean.Contains(" | ", StringComparison.Ordinal)) clean = clean.Split(" | ", 2, StringSplitOptions.TrimEntries)[0];
        return clean.Trim();
    }

    private sealed record LyricsData(string? PlainText, List<SyncedLine> Lines);
    private sealed record SyncedLine(double Seconds, string Text);
    private void DragWindow(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
