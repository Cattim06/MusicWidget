using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace MusicWidget;

public record LyricLine(TimeSpan Start, string Text);

public class Track
{
    public string Title = "", Artist = "", Source = "";
    public int Seconds;
    public bool IsUrl;
    public override string ToString() => $"{Title} - {Artist}";
}

public partial class MainWindow : Window
{
    static readonly HttpClient http = new();

    LibVLC lib = null!;
    MediaPlayer mp = null!;
    List<Track> tracks = new();
    int cur = -1;
    List<LyricLine> lines = new();
    DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    DispatcherTimer hide = new() { Interval = TimeSpan.FromSeconds(5) };

    public MainWindow()
    {
        InitializeComponent();
        Core.Initialize();
        lib = new LibVLC();
        mp = new MediaPlayer(lib);
        mp.EndReached += (_, _) => Dispatcher.BeginInvoke(new Action(OnEnded));

        timer.Tick += (_, _) => UpdateLyric();
        timer.Start();

        hide.Tick += (_, _) => { Controls.Visibility = Visibility.Collapsed; hide.Stop(); };
        Controls.MouseMove += (_, _) => { hide.Stop(); hide.Start(); };

        ShowVinyl(true);
    }

    // ---------- Đĩa / lời ----------
    void ShowVinyl(bool on)
    {
        Vinyl.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Lyric.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------- LRC ----------
    static List<LyricLine> ParseLrc(string lrc)
    {
        var re = new Regex(@"\[(\d+):(\d+(?:\.\d+)?)\](.*)");
        var list = new List<LyricLine>();
        foreach (var l in lrc.Split('\n'))
        {
            var m = re.Match(l);
            if (!m.Success) continue;
            var t = TimeSpan.FromSeconds(int.Parse(m.Groups[1].Value) * 60 +
                    double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            list.Add(new LyricLine(t, m.Groups[3].Value.Trim()));
        }
        return list;
    }

    static string CleanTitle(string s) =>
        Regex.Replace(s, @"\(.*?\)|\[.*?\]", "").Split(" - ")[0].Trim();

    async Task<List<LyricLine>> FetchLyrics(Track t)
    {
        // 1. File .lrc cùng tên cạnh file nhạc
        if (!t.IsUrl)
        {
            var lrcPath = Path.ChangeExtension(t.Source, ".lrc");
            if (File.Exists(lrcPath)) return ParseLrc(await File.ReadAllTextAsync(lrcPath));
        }

        try
        {
            // 2. Khớp chính xác
            var exact = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(t.Title)}" +
                        $"&artist_name={Uri.EscapeDataString(t.Artist)}&duration={t.Seconds}";
            var r = await http.GetAsync(exact);
            if (r.IsSuccessStatusCode)
            {
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                if (d.RootElement.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String)
                    return ParseLrc(sl.GetString()!);
            }

            // 3. Tìm mờ, thử vài kiểu từ khóa
            foreach (var query in new[] { t.Title, CleanTitle(t.Title) + " " + t.Artist, CleanTitle(t.Title) })
            {
                var json = await http.GetStringAsync($"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}");
                using var doc = JsonDocument.Parse(json);
                string? best = null;
                double bestDiff = double.MaxValue;
                foreach (var it in doc.RootElement.EnumerateArray())
                {
                    if (!it.TryGetProperty("syncedLyrics", out var s) || s.ValueKind != JsonValueKind.String) continue;
                    double diff = Math.Abs(it.GetProperty("duration").GetDouble() - t.Seconds);
                    if (diff < bestDiff) { bestDiff = diff; best = s.GetString(); }
                }
                if (best != null && bestDiff <= 8) return ParseLrc(best);
            }
        }
        catch { }
        return new();
    }

    // ---------- Phát nhạc ----------
    async Task PlayIndex(int i)
    {
        cur = i;
        var t = tracks[i];
        var media = t.IsUrl ? new Media(lib, new Uri(t.Source)) : new Media(lib, t.Source, FromType.FromPath);
        mp.Play(media);
        mp.SetRate(CurrentRate());
        PlayBtn.Content = "⏸";
        Lyric.Text = "♪";
        ShowVinyl(false);
        lines = new();
        lines = await FetchLyrics(t);
    }

    void OnEnded()
    {
        if (LoopBtn.IsChecked == true) _ = PlayIndex(cur);
        else if (cur + 1 < tracks.Count) _ = PlayIndex(cur + 1);
        else ShowVinyl(true);
    }

    float CurrentRate() =>
        float.Parse(((ComboBoxItem)SpeedBox.SelectedItem).Content.ToString()!.TrimEnd('x'), CultureInfo.InvariantCulture);

    void Speed_Changed(object s, SelectionChangedEventArgs e) { if (mp != null) mp.SetRate(CurrentRate()); }

    void Play_Click(object s, RoutedEventArgs e)
    {
        bool wasPlaying = mp.IsPlaying;
        mp.SetPause(wasPlaying);
        PlayBtn.Content = wasPlaying ? "▶" : "⏸";
    }

    void Next_Click(object s, RoutedEventArgs e) { if (cur + 1 < tracks.Count) _ = PlayIndex(cur + 1); }
    void Prev_Click(object s, RoutedEventArgs e) { if (cur > 0) _ = PlayIndex(cur - 1); }
    void PlayList_DoubleClick(object s, MouseButtonEventArgs e) { if (PlayList.SelectedIndex >= 0) _ = PlayIndex(PlayList.SelectedIndex); }

    // ---------- Thêm bài ----------
    void Add_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Audio|*.mp3;*.flac;*.m4a;*.wav" };
        if (dlg.ShowDialog() != true) return;
        foreach (var f in dlg.FileNames)
        {
            using var tf = TagLib.File.Create(f);
            tracks.Add(new Track
            {
                Title = tf.Tag.Title ?? Path.GetFileNameWithoutExtension(f),
                Artist = tf.Tag.FirstPerformer ?? "",
                Seconds = (int)tf.Properties.Duration.TotalSeconds,
                Source = f
            });
        }
        RefreshList();
    }

    async Task AddUrl(string url)
    {
        string Run(params string[] a)
        {
            var p = Process.Start(new ProcessStartInfo("yt-dlp.exe", string.Join(" ", a))
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var o = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return o;
        }
        var info = await Task.Run(() => Run("--print", "title", "--print", "uploader", "--print", "duration", $"\"{url}\"").Split('\n'));
        var stream = await Task.Run(() => Run("-g", "-f", "bestaudio", $"\"{url}\""));
        tracks.Add(new Track { Title = info[0], Artist = info[1], Seconds = int.Parse(info[2]), Source = stream, IsUrl = true });
        RefreshList();
    }

    void RefreshList() { PlayList.ItemsSource = null; PlayList.ItemsSource = tracks; }

    // ---------- Hiện lời ----------
    void UpdateLyric()
    {
        if (lines.Count == 0 || !mp.IsPlaying) return;
        var pos = TimeSpan.FromMilliseconds(mp.Time);
        int idx = lines.FindLastIndex(l => l.Start <= pos);
        if (idx < 0) { Lyric.Text = "♪"; return; }

        var end = idx + 1 < lines.Count ? lines[idx + 1].Start : lines[idx].Start + TimeSpan.FromSeconds(4);
        var words = lines[idx].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        double t = Math.Clamp((pos - lines[idx].Start) / (end - lines[idx].Start), 0, 1);
        int shown = (int)Math.Ceiling(t * words.Length);
        Lyric.Text = string.Join(" ", words.Take(shown));
    }

    // ---------- Kéo thả / bấm ----------
    void Lyric_MouseDown(object s, MouseButtonEventArgs e)
    {
        double l = Left, t = Top;
        DragMove();
        if (Math.Abs(Left - l) < 2 && Math.Abs(Top - t) < 2)
        {
            Controls.Visibility = Controls.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            hide.Stop(); hide.Start();
        }
    }
}