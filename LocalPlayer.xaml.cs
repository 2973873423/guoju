using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Guoju;

public partial class LocalPlayer : Window
{
    record History(string Last, Dictionary<string, double> Positions);
    readonly string state;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    History history = new("", new());
    string current = "";
    bool playing, updating;

    internal static FileInfo[] ListFiles(string folder)
    {
        var dir = new DirectoryInfo(folder);
        // ponytail: 仅列出所选目录内的 MP4，避免递归扫描整块磁盘。
        return dir.Exists ? dir.GetFiles("*.mp4").OrderBy(x => x.Name.Contains("-预览-")).ThenBy(x => x.Name).ToArray() : [];
    }

    public LocalPlayer(string folder, string? selected, string? testState = null)
    {
        InitializeComponent();
        state = testState ?? Path.Combine(MainWindow.StateDir, "playback.json");
        Movie.IsMuted = testState != null;
        FolderName.ToolTip = FolderName.Text = folder;
        if (File.Exists(state))
        {
            try
            {
                if (JsonSerializer.Deserialize<History>(File.ReadAllText(state)) is { Positions: not null } previous)
                    history = previous;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            { Title += "  ·  未能读取历史进度"; }
        }
        var files = ListFiles(folder);
        Files.ItemsSource = files;
        timer.Tick += (_, _) => {
            if (!Controls.IsEnabled || Seek.IsMouseCaptureWithin) return;
            updating = true;
            Seek.Value = Movie.Position.TotalSeconds;
            Clock.Text = Math.Floor(Seek.Value / 60) + ":" + ((int)Seek.Value % 60).ToString("00")
                + " / " + Math.Floor(Seek.Maximum / 60) + ":" + ((int)Seek.Maximum % 60).ToString("00");
            updating = false;
        };
        Closed += (_, _) => {
            timer.Stop();
            Remember();
            Movie.Close();
            if (current.Length == 0) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(state)!);
                File.WriteAllText(state + ".tmp", JsonSerializer.Serialize(history with { Last = current }));
                File.Move(state + ".tmp", state, true);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "续播位置未保存"); }
        };
        Loaded += (_, _) => {
            var file = selected == null ? files.FirstOrDefault(f => f.FullName == history.Last) ?? files.FirstOrDefault()
                : files.FirstOrDefault(f => f.FullName == selected);
            if (selected != null && file == null) Notice.Text = "所选文件已移动或删除，请重新搜索。";
            if (file != null) Files.SelectedItem = file;
        };
    }

    void Remember()
    {
        if (Controls.IsEnabled)
            history.Positions[current] = Movie.Position.TotalSeconds >= Seek.Maximum - 1 ? 0 : Movie.Position.TotalSeconds;
    }

    void SelectFile(object sender, RoutedEventArgs e)
    {
        if (Files.SelectedItem is not FileInfo file) return;
        Remember();
        Controls.IsEnabled = false;
        Movie.Close();
        current = file.FullName;
        Notice.Text = "正在打开本地视频…";
        Movie.Source = new Uri(current);
        Movie.Play();
        Files.ScrollIntoView(file);
    }

    void Ready(object sender, RoutedEventArgs e)
    {
        if (!Movie.NaturalDuration.HasTimeSpan) { Notice.Text = "无法读取视频时长。"; Movie.Close(); return; }
        Notice.Text = "";
        Seek.Maximum = Movie.NaturalDuration.TimeSpan.TotalSeconds;
        double seconds = history.Positions.GetValueOrDefault(current);
        Movie.Position = TimeSpan.FromSeconds(seconds > 0 && seconds < Seek.Maximum - 1 ? seconds : 0);
        Controls.IsEnabled = playing = true;
        Pause.Content = "暂停";
        timer.Start();
    }

    void Failed(object sender, ExceptionRoutedEventArgs e)
    {
        Controls.IsEnabled = playing = false;
        Notice.Text = "无法播放此文件，请检查文件和系统解码器。";
    }

    void Ended(object sender, RoutedEventArgs e)
    {
        history.Positions[current] = 0;
        Movie.Stop();
        playing = false;
        Pause.Content = "重播";
    }

    void SeekTo(object sender, RoutedEventArgs e)
    {
        if (!updating && Controls.IsEnabled) Movie.Position = TimeSpan.FromSeconds(Seek.Value);
    }

    void Toggle(object sender, RoutedEventArgs e)
    {
        if (!Controls.IsEnabled) return;
        if (playing) Movie.Pause(); else Movie.Play();
        playing = !playing;
        Pause.Content = playing ? "暂停" : "播放";
    }

    void Restart(object sender, RoutedEventArgs e)
    {
        Movie.Position = TimeSpan.Zero;
        if (!playing) Toggle(sender, e);
    }

    void Previous(object sender, RoutedEventArgs e) { if (Files.SelectedIndex > 0) Files.SelectedIndex--; }
    void Next(object sender, RoutedEventArgs e) { if (Files.SelectedIndex + 1 < Files.Items.Count) Files.SelectedIndex++; }

    internal static async Task Check(string folder)
    {
        var state = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            for (int pass = 0; pass < 2; pass++)
            {
                var player = new LocalPlayer(folder, null, state) { ShowInTaskbar = false, Opacity = 0 };
                player.Show();
                if (pass == 0) player.Next(player, new RoutedEventArgs());
                for (int n = 0; n < 100 && !player.Controls.IsEnabled; n++) await Task.Delay(100);
                if (!player.Controls.IsEnabled || player.Files.SelectedIndex != 1)
                    throw new InvalidDataException(player.Notice.Text + " 未能切换或恢复到第二个文件。");
                if (pass == 0) player.Seek.Value = 4;
                await Task.Delay(700);
                player.Toggle(player, new RoutedEventArgs());
                if (player.playing || player.Movie.Position.TotalSeconds is < 3 or > 8)
                    throw new InvalidDataException($"第 {pass + 1} 次播放位置异常 {player.Movie.Position}");
                player.Close();
            }
        }
        finally { File.Delete(state); }
    }

    void Shortcut(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Space: case Key.K: if (!e.IsRepeat) Toggle(sender, e); break;
            case Key.PageUp: Previous(sender, e); break;
            case Key.PageDown: Next(sender, e); break;
            case Key.Left: Seek.Value -= 5; break;
            case Key.Right: Seek.Value += 5; break;
            default: return;
        }
        e.Handled = true;
    }
}
