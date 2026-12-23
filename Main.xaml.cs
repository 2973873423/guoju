using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Guoju;

public record Show(int rank, string seriesId, string title, string cover, string heatText,
    string[] tags, int episodeCount, string[] episodeVids, string description)
{
    public string Info => (episodeCount > 0 ? $"全 {episodeCount} 集" : "红果短剧") + (tags.Length > 0 ? "    ·    " + string.Join("  /  ", tags.Take(2)) : "");
    public string Player(int index) => $"https://hongguoduanju.com/player/{seriesId}" +
        (index == 0 ? "" : "/" + episodeVids[index]);
    public override string ToString() => title;
}

public partial class MainWindow : Window
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(30) };
    internal static readonly string StateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Guoju");
    readonly string folderFile = Path.Combine(StateDir, "folder.txt");
    readonly string sourcesFile = Path.Combine(StateDir, "disabled.txt");
    CancellationTokenSource? rankRequest;
    string Output = Path.Combine(AppContext.BaseDirectory, "导出");
    readonly bool check = Environment.GetCommandLineArgs().Contains("--check");
    Show[] shows = [];
    string? saved;
    CancellationTokenSource? batch;
    bool exporting => batch != null;

    [STAThread]
    public static int Main() => new Application().Run(new MainWindow());

    public MainWindow()
    {
        InitializeComponent();
        Http.DefaultRequestHeaders.Referrer = new Uri("https://hongguoduanju.com/");
        bool linkCheck = Environment.GetCommandLineArgs().Contains("--check-link");
        bool catalogCheck = Environment.GetCommandLineArgs().Contains("--check-catalog");
        bool localCheck = linkCheck || catalogCheck || Environment.GetCommandLineArgs().Contains("--check-local");
        if (!check && !localCheck)
        {
            try
            {
                if (File.Exists(sourcesFile))
                {
                    var disabled = File.ReadAllLines(sourcesFile);
                    EnableRank.IsChecked = !disabled.Contains("hongguo");
                    EnableTube.IsChecked = !disabled.Contains("youtube");
                }
                if (File.Exists(folderFile))
                {
                    var folder = File.ReadAllText(folderFile);
                    if (Path.IsPathFullyQualified(folder)) Output = folder;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { MessageBox.Show(ex.Message, "无法读取设置"); }
        }
        DirLabel.Text = Output;
        ShowFolder.ToolTip = DirLabel.ToolTip = Output;
        if (localCheck)
        {
            ShowInTaskbar = false;
            Opacity = 0;
            Loaded += async (_, _) =>
            {
                try
                {
                    if (catalogCheck)
                    {
                        await CheckCatalog();
                        Application.Current.Shutdown(0);
                        return;
                    }
                    if (linkCheck)
                    {
                        await CheckLink();
                        Application.Current.Shutdown(0);
                        return;
                    }
                    EnableRank.IsChecked = EnableTube.IsChecked = false;
                    ApplySources(this, new RoutedEventArgs());
                    if (TubeIndex.IsVisible || !Query.IsEnabled || rankRequest != null)
                        throw new InvalidDataException("未能关闭在线来源。");
                    EnableTube.IsChecked = true;
                    ApplySources(EnableTube, new RoutedEventArgs());
                    if (TubeIndex.Visibility != Visibility.Visible || !Query.IsEnabled || rankRequest != null)
                        throw new InvalidDataException("站源开关互相影响。");
                    await CheckSearch();
                    await LocalPlayer.Check(Output);
                    Application.Current.Shutdown(0);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "local-error.txt"), ex.ToString());
                    Application.Current.Shutdown(1);
                }
            };
        }
        else Loaded += ApplySources;
        Closed += (_, _) => { detailRequest?.Cancel(); search?.Cancel(); };
        Closing += (_, e) => {
            if (exporting) { e.Cancel = true; Status.Text = "正在导出，请在完成后关闭窗口。"; }
        };
    }

    void OpenSources(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
    }

    void ChangeSources(object sender, RoutedEventArgs e)
    {
        ApplySources(sender, e);
        try
        {
            Directory.CreateDirectory(StateDir);
            File.WriteAllLines(sourcesFile, new[] { EnableRank.IsChecked ? "" : "hongguo", EnableTube.IsChecked ? "" : "youtube" });
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "本次设置已生效，但无法保存"); }
    }

    void ApplySources(object sender, RoutedEventArgs e)
    {
        TubeIndex.Visibility = WebSearch.Visibility = EnableTube.IsChecked ? Visibility.Visible : Visibility.Collapsed;
        SearchButton.IsEnabled = EnableRank.IsChecked || EnableTube.IsChecked;
        if (Results.Visibility == Visibility.Visible)
        {
            if (sender == EnableTube) ShowTube([]);
            else ShowRed();
            SearchHint.Text = SearchButton.IsEnabled ? "按 Enter 联网搜索已启用的来源" : "仅搜索保存目录";
        }
        if (sender == EnableTube) return;
        Channels.IsEnabled = EnableRank.IsChecked;
        Reload.Visibility = EnableRank.IsChecked ? Visibility.Visible : Visibility.Collapsed;
        if (EnableRank.IsChecked)
        {
            Empty.Text = "正在读取红果热播榜…";
            LoadRank(sender, e);
            return;
        }
        rankRequest?.Cancel();
        shows = found = [];
        More.Visibility = MoreSearch.Visibility = Visibility.Collapsed;
        search?.Cancel();
        search = null;
        Rank.ItemsSource = null;
        Detail.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
        Empty.Text = "红果热播榜已关闭，可在站源管理中重新启用。";
    }

    // ponytail: 只读取官网首屏公开数据，页面结构变化时停止导出，待更新解析规则。
    static JsonElement Page(string html, string marker = "_ROUTER_DATA = ")
    {
        int start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException("官网未返回剧集信息，请稍后刷新。");
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[(start + marker.Length)..]));
        var root = JsonElement.ParseValue(ref reader);
        return root.TryGetProperty("loaderData", out var data)
            ? data.EnumerateObject().Last(p => p.Value.ValueKind == JsonValueKind.Object).Value : root;
    }

    static async Task<Show[]> ReadRank(string path, CancellationToken token)
    {
        var page = Page(await Http.GetStringAsync("https://hongguoduanju.com/rank/" + path, token));
        return page.GetProperty("content").GetProperty("rankList").Deserialize<Show[]>()!
            .Where(s => s.title is { Length: > 0 } && s.tags != null && s.episodeVids is { Length: > 0 } && Regex.IsMatch(s.seriesId, @"^\d+$")
                && s.episodeVids.All(id => Regex.IsMatch(id, @"^[\w-]+$"))
                && Uri.TryCreate(s.cover, UriKind.Absolute, out var cover) && cover.Scheme == "https")
            .ToArray();
    }

    async void LoadRank(object sender, RoutedEventArgs e) => await LoadChannel(sender);

    async Task LoadChannel(object sender)
    {
        if (!EnableRank.IsChecked) return;
        string target = sender is Button b && b.Tag is string key ? key : channel;
        bool more = sender == More;
        rankRequest?.Cancel();
        using var request = new CancellationTokenSource();
        rankRequest = request;
        More.IsEnabled = Reload.IsEnabled = false;
        ChannelName.Text = "加载中…";
        try
        {
            (Show[] fresh, string next) = target == "热榜" ? (await ReadRank("hot-drama", request.Token), "") :
                await BrowsePage(false, target, more ? nextPage : "", request.Token);
            if (request.IsCancellationRequested) return;
            if (fresh.Length == 0 && !more) throw new InvalidDataException("这个频道暂无可选剧集。");
            var previous = shows;
            shows = (more ? previous.Concat(fresh) : fresh).DistinctBy(s => s.seriesId)
                .Select((s, i) => s with { rank = i+1 }).ToArray();
            channel = target;
            nextPage = next;
            More.Visibility = next.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            More.Content = $"加载更多  ·  已载入 {shows.Length} 部";
            Reload.Content = "刷新";
            Reload.ToolTip = null;
            if (more && Rank.ItemsSource is System.Collections.ObjectModel.ObservableCollection<Show> loaded)
            {
                foreach (var item in shows.Skip(previous.Length)) loaded.Add(item);
            }
            else
            {
                Rank.ItemsSource = new System.Collections.ObjectModel.ObservableCollection<Show>(shows);
                Rank.SelectedIndex = 0;
            }
            Empty.Visibility = Visibility.Collapsed;
            if (Results.IsVisible) ShowRed();
            if (check) await Check();
        }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            if (check)
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "check-error.txt"), ex.ToString());
                Application.Current.Shutdown(1);
                return;
            }
            if (Results.IsVisible) ShowRed("  ·  总榜刷新失败");
            if (shows.Length > 0 || Rank.SelectedItem != null)
            {
                Reload.Content = "重试";
                Reload.ToolTip = "刷新失败，保留上一次结果。\n" + ex.Message;
                return;
            }
            Empty.Text = "红果暂不可用，仍可打开本地剧库。\n" + ex.Message;
            Detail.Visibility = Visibility.Collapsed;
            Empty.Visibility = Visibility.Visible;
        }
        finally
        {
            if (rankRequest == request)
            {
                rankRequest = null;
                More.IsEnabled = Reload.IsEnabled = true;
                ChannelName.Text = $"红果 · {channel}";
            }
        }
    }

    void SelectShow(object sender, SelectionChangedEventArgs e)
    {
        Detail.Visibility = Rank.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
        detailRequest?.Cancel();
        currentShow = null;
        Episodes.ItemsSource = null;
        Detail.DataContext = Rank.SelectedItem;
        if (Rank.SelectedItem is not Show show) return;
        Multiple.IsChecked = false;
        Episodes.SelectionMode = SelectionMode.Single;
        BeginAt.Text = "1";
        EndAt.Text = "";
        detailReady = LoadDetail(show);
    }

    void SwitchMode(object sender, RoutedEventArgs e)
    {
        int index = Math.Max(0, Episodes.SelectedIndex);
        Episodes.SelectionMode = Multiple.IsChecked == true ? SelectionMode.Multiple : SelectionMode.Single;
        Episodes.SelectedIndex = index;
    }

    void SelectAllEpisodes(object sender, RoutedEventArgs e) =>
        SelectMany(Episodes.Items.Cast<Episode>().Where(ep => ep.Linked).ToArray());

    void SelectEpisode(object sender, SelectionChangedEventArgs e) => UpdateSelection();

    static async Task<JsonElement[]> Probe(string path, CancellationToken token)
    {
        using var tool = Process.Start(new ProcessStartInfo("ffprobe.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-v", "error", "-protocol_whitelist", "file", "-f", "mov", "-count_frames",
                "-show_entries", "stream=codec_type,width,height,duration,nb_read_frames", "-of", "json", path }
        })!;
        using var cancel = token.Register(() => Kill(tool));
        var errors = tool.StandardError.ReadToEndAsync();
        string json = await tool.StandardOutput.ReadToEndAsync();
        await tool.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        if (tool.ExitCode != 0 || (await errors).Length > 0)
            throw new InvalidDataException("MP4 解码失败，未保存。");
        return JsonSerializer.Deserialize<JsonElement>(json).GetProperty("streams").EnumerateArray()
            .Where(t => t.TryGetProperty("nb_read_frames", out var n) && int.TryParse(n.GetString(), out int count) && count > 0)
            .ToArray();
    }

    static Uri MediaAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var media) || media.Scheme is not ("https" or "http") ||
            !media.IsDefaultPort || media.UserInfo.Length != 0 ||
            !Regex.IsMatch(media.IdnHost, @"\.(qznovelvod|fqnovelvod|douyinvod|smtcdns)\.com$"))
            throw new InvalidDataException("返回的视频地址异常，已停止。");
        return new UriBuilder(media) { Scheme = "https", Port = -1 }.Uri;
    }

    async Task<(string path, string message, double verified)> Download(Show show, Episode ep, CancellationToken token)
    {
        string prefix = $"《{Clean(show.title)}》第{ep.Number:D2}集";
        if (ep.CanCheck)
        {
            SetTask("正在查询单集片源…");
            var result = await RunTool("playback.exe", token, ep.Id);
            if (Field(result, "id") != ep.Id) throw new InvalidDataException("返回的分集 ID 不符。");
            string status = Field(result, "status");
            if (status == "protected")
            {
                string mediaUrl = Field(result, "url"), mediaKey = Field(result, "key"), audioUrl = Field(result, "audio");
                if (mediaUrl.Length > 0 && mediaKey.Length > 0)
                    return await SaveProtected(MediaAddress(mediaUrl), audioUrl.Length > 0 ? MediaAddress(audioUrl) : null, mediaKey, prefix, token);
                throw new ProtectedEpisodeException();
            }
            var address = status switch
            {
                "file" => MediaAddress(Field(result, "url")),
                "empty" => throw new InvalidDataException("匿名查询未返回播放信息。"),
                "unavailable" => throw new InvalidDataException("暂无公开的单文件片源。"),
                _ => throw new InvalidDataException("片源查询失败，请稍后重试。")
            };
            return await SaveMedia(address, prefix, 0, false, token);
        }
        int index = ep.Number - 1;
        string html = await Http.GetStringAsync(show.Player(index), token);
        var page = Page(html);
        string vid = show.episodeVids[index];
        if (page.GetProperty("vid").GetString() != vid || page.GetProperty("series_id").GetString() != show.seriesId)
            throw new InvalidDataException("官网返回的剧集与所选集数不符，已停止。");
        double expected = page.TryGetProperty("publicVideoSeo", out var info)
            && info.TryGetProperty("durationSeconds", out var value) ? value.GetDouble() : 0;
        foreach (var file in Directory.EnumerateFiles(Output, prefix + "-*.mp4"))
        {
            var label = Regex.Match(Path.GetFileName(file), @"-(完整单集|符合目录时长)-(\d+(?:[.,]\d+)?)秒(?: \(\d+\))?\.mp4$");
            if (!label.Success) continue;
            try
            {
                var existing = await Inspect(file, token);
                if (expected > 0 ? Math.Abs(existing.duration - expected) <= .5 :
                    ep.Seconds > 0 ? (int)existing.duration == ep.Seconds :
                    label.Groups[1].Value == "完整单集" &&
                    double.TryParse(label.Groups[2].Value.Replace(',', '.'), CultureInfo.InvariantCulture, out var marked)
                    && Math.Abs(marked - existing.duration) <= .01)
                    return (file, $"已跳过 · 已有分集 {existing.duration:0.##} 秒", existing.duration);
            }
            catch (InvalidDataException) { /* 损坏的旧文件保留，另存新文件。 */ }
        }
        using var response = await Http.PostAsJsonAsync(
            "https://hongguoduanju.com/api/video/protected/fallback-play-info", new { item_id = vid }, token);
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            throw new InvalidDataException("官网没有开放本集的 MP4，可尝试官网播放。");
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        Uri media;
        if (data.TryGetProperty("main_url", out var url) && !string.IsNullOrEmpty(url.GetString()))
        {
            media = MediaAddress(url.GetString()!);
        }
        else
        {
            var link = Regex.Match(html, @"href=""(/video/public/[\w-]+/\d+p\.mp4)""");
            if (!link.Success || !link.Groups[1].Value.StartsWith("/video/public/" + vid + "/", StringComparison.Ordinal))
                throw new InvalidDataException("本集没有公开 MP4 链接，可在官网播放。");
            media = new Uri("https://hongguoduanju.com" + link.Groups[1].Value);
        }
        return await SaveMedia(media, prefix, expected, false, token);
    }

    static async Task<(double duration, string size)> Inspect(string tmp, CancellationToken token)
    {
        var tracks = await Probe(tmp, token);
        var video = tracks.FirstOrDefault(t => t.GetProperty("codec_type").GetString() == "video");
        var audio = tracks.FirstOrDefault(t => t.GetProperty("codec_type").GetString() == "audio");
        if (video.ValueKind == JsonValueKind.Undefined || audio.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("未检测到可解码的画面和声音，未保存。");
        static double Duration(JsonElement t) => double.Parse(t.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        double duration = Duration(video);
        if (!(duration > 0 && Math.Abs(duration - Duration(audio)) < 1))
            throw new InvalidDataException("音视频时长异常，未保存。");
        return (duration, $"{video.GetProperty("width")} × {video.GetProperty("height")}");
    }

    void OpenPlayer(object sender, RoutedEventArgs e)
    {
        if (currentShow != null && Episodes.SelectedItem is Episode { Linked: true } ep)
            Open(currentShow.Player(ep.Number - 1));
    }
    void PlayLocal(object sender, RoutedEventArgs e) => ShowLibrary(saved);
    void Library(object sender, RoutedEventArgs e) => ShowLibrary(null);
    void ShowLibrary(string? file)
    {
        try { new LocalPlayer(Output, file) { Owner = this }.ShowDialog(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "本地剧库不可用"); }
    }
    void OpenYouTube(object sender, RoutedEventArgs e)
    {
        var page = Path.Combine(AppContext.BaseDirectory, "YouTube找剧.html");
        Open(File.Exists(page) ? page : "https://www.youtube.com/");
    }
    void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 MP4 保存目录与本地剧库", InitialDirectory = Output };
        if (exporting || dialog.ShowDialog(this) != true) return;
        try
        {
            Directory.CreateDirectory(StateDir);
            File.WriteAllText(folderFile, dialog.FolderName);
            Output = DirLabel.Text = dialog.FolderName;
            ShowFolder.ToolTip = DirLabel.ToolTip = Output;
            if (ViewQueue.IsVisible || Downloads.IsVisible)
            {
                Destination.Text = Output;
                if (Downloads.IsVisible) Prepare();
                else ViewQueue.Visibility = Visibility.Collapsed;
            }
            localFiles = null;
            if (Results.IsVisible) localUpdate = ShowLocal();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "无法记住保存目录"); }
    }
    void Folder(object sender, RoutedEventArgs e)
    {
        try { Open(Directory.CreateDirectory(Output).FullName); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "无法创建保存目录"); }
    }
    static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show(e.Message, "无法打开"); }
    }

    async Task Check()
    {
        var show = shows.FirstOrDefault(s => s.seriesId == "7716027118269778969") ?? shows[0];
        Rank.SelectedItem = show;
        Detail.IsEnabled = true;
        Query.Text = show.title;
        await RunSearch();
        await localUpdate;
        await Capture("search.png");
        if (RedHits.Items.Count == 0)
            throw new InvalidDataException($"{RedState.Text} / {LocalState.Text}");
        OpenResult(new Button { DataContext = RedHits.Items[0] }, new RoutedEventArgs());
        await detailReady;
        if (!ReferenceEquals(Rank.SelectedItem, show) || Episodes.SelectedIndex < 0 || Query.Text.Length != 0)
            throw new InvalidDataException("无法从搜索结果返回选集。");
        if (Environment.GetCommandLineArgs().Contains("--batch")) SelectAllEpisodes(this, new RoutedEventArgs());
        await ExportSelected();
        if (saved == null || pending.Count > 0 || (show.seriesId == "7716027118269778969" && !Tasks.Items[0].ToString()!.Contains("117.63")))
            throw new InvalidDataException(string.Join(" / ", Tasks.Items.Cast<string>()) + " / " + Status.Text);
        await Capture("download.png");
        CloseDownload(this, new RoutedEventArgs());
        await Capture("check.png");
        Application.Current.Shutdown(0);
    }

    async Task Capture(string name)
    {
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var panel = (FrameworkElement)Content;
        var image = new RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render((Visual)Content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var f = File.Create(Path.Combine(AppContext.BaseDirectory, name));
        png.Save(f);
    }
}

