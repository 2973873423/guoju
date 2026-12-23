using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Xml.Linq;
using System.Runtime.InteropServices;

namespace Guoju;

public partial class MainWindow
{
    record Hit(string Title, string Note, string Action, Show? Drama = null, string? Video = null, string? File = null)
    {
        public Visibility DownloadVisibility => Video == null ? Visibility.Collapsed : Visibility.Visible;
    }
    static readonly HttpClient YouTube = new() { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 8_000_000 };
    CancellationTokenSource? search;

    Hit[]? snapshot;
    Task<FileInfo[]>? localFiles;
    Task localUpdate = Task.CompletedTask;
    async Task CheckSearch()
    {
        Query.Text = "《閃婚 老公動了心》";
        await localUpdate;
        if (TubeHits.Items.Count != 1 || ((Hit)TubeHits.Items[0]).Video != "ZPSvA2ELKVc" ||
            RedHits.Items.Count != 0 || LocalHits.Items.Count < 2)
            throw new InvalidDataException($"{TubeState.Text} / {RedState.Text} / {LocalState.Text}");
        Query.Text = "南万镇迷局";
        if (TubeHits.Items.Count != 1 || !((Hit)TubeHits.Items[0]).Note.Contains("待核对"))
            throw new InvalidDataException("同名候选核对失败");
        EnableTube.IsChecked = false;
        ApplySources(EnableTube, new RoutedEventArgs());
        Query.Text = "闪婚";
        await localUpdate;
        if (TubeHits.Items.Count != 0 || LocalHits.Items.Count < 2) throw new InvalidDataException("离线搜索失败");
        Query.Clear();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int LCMapStringEx(string locale, uint flags, string source, int length,
        [Out] char[] result, int capacity, nint version, nint reserved, nint sort);

    static string KeyText(string text)
    {
        var clean = Regex.Replace(text.Normalize(NormalizationForm.FormKC), @"[^\p{L}\p{N}]", "").ToUpperInvariant();
        if (clean.Length == 0) return clean;
        const uint simplifiedChinese = 0x02000000;
        var result = new char[clean.Length];
        int n = LCMapStringEx("zh-CN", simplifiedChinese, clean, clean.Length, result, result.Length, 0, 0, 0);
        return n > 0 ? new string(result, 0, n) : clean;
    }
    string Term => KeyText(Query.Text);
    string TubeUrl => "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(Query.Text.Trim());

    void SearchKeys(object sender, KeyEventArgs e)
    {
        if (Downloads.IsVisible)
        {
            if (e.Key == Key.Escape && !exporting) CloseDownload(sender, e);
            else if (e.Key == Key.Enter && Address.IsKeyboardFocused && Start.IsEnabled) StartDownload(sender, e);
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { Query.Focus(); Query.SelectAll(); }
        else if (e.Key == Key.Escape && Query.Text.Length > 0) Query.Clear();
        else if (e.Key == Key.Enter && Query.IsKeyboardFocused && SearchButton.IsEnabled) SearchOnline(sender, e);
        else return;
        e.Handled = true;
    }

    void ClearSearch(object sender, RoutedEventArgs e) => Query.Clear();
    void SearchYouTube(object sender, RoutedEventArgs e) => Open(TubeUrl);
    void FindShow(object sender, RoutedEventArgs e)
    {
        if (Rank.SelectedItem is Show show) Query.Text = show.title;
        Query.Focus();
    }

    void OpenResult(object sender, RoutedEventArgs e)
    {
        var hit = (Hit)((Button)sender).DataContext;
        if (hit.Drama is Show show)
        {
            if (!check) rankRequest?.Cancel();
            Query.Clear();
            var current = shows.FirstOrDefault(s => s.seriesId == show.seriesId);
            if (current == null) Rank.ItemsSource = shows.Prepend(show);
            Rank.SelectedItem = current ?? show;
            Rank.ScrollIntoView(Rank.SelectedItem);
            Empty.Visibility = Visibility.Collapsed;
            Episodes.Focus();
        }
        else if (hit.Video != null) Open("https://www.youtube.com/watch?v=" + hit.Video);
        else if (hit.File != null) ShowLibrary(hit.File);
    }

    void Filter(object sender, RoutedEventArgs e)
    {
        search?.Cancel();
        search = null;
        found = [];
        nextSearch = "";
        MoreSearch.Visibility = Visibility.Collapsed;
        bool active = Query.Text.Trim().Length > 0;
        Hint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        Results.Visibility = Clear.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        Home.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        if (!active) { localFiles = null; return; }
        RedScroll.ScrollToHome();
        TubeScroll.ScrollToHome();
        LocalScroll.ScrollToHome();
        SearchHint.Text = !SearchButton.IsEnabled ? "仅搜索保存目录" : "当前显示已载入的结果，按 Enter 联网搜索";
        ShowRed();
        ShowTube([]);
        localUpdate = ShowLocal();
    }

    void ShowRed(string status = "")
    {
        var term = Term;
        var all = shows;
        var hits = (EnableRank.IsChecked ? found : Array.Empty<Show>()).Concat(all.Where(s => EnableRank.IsChecked && term.Length > 0 &&
                (KeyText(s.title).Contains(term) || s.tags.Any(t => KeyText(t).Contains(term))))).DistinctBy(s => s.seriesId)
            .OrderByDescending(s => KeyText(s.title) == term)
            .Select(s => new Hit(s.title, s.Info, s.episodeVids.Length == 0 ? "查看分集目录  ›" : $"查看选集  ·  {s.episodeVids.Length} 集有链接  ›", Drama: s)).ToArray();
        RedHits.ItemsSource = hits;
        RedState.Text = !EnableRank.IsChecked ? "已在站源管理中关闭" :
            $"{hits.Length} 部结果  ·  在线 {found.Length} 部" + status;
    }

    async Task ShowLocal()
    {
        LocalHits.ItemsSource = null;
        LocalState.Text = "正在读取保存目录…";
        var folder = Output;
        var files = localFiles ??= Task.Run(() => LocalPlayer.ListFiles(folder));
        try
        {
            var list = await files;
            if (files != localFiles) return;
            var term = Term;
            var hits = list.Where(f => term.Length > 0 && KeyText(Path.GetFileNameWithoutExtension(f.Name)).Contains(term))
                .Select(f => {
                    var name = Path.GetFileNameWithoutExtension(f.Name);
                    var parts = Regex.Match(name, @"^《(.+)》第(\d+)集-(.+)$");
                    var title = parts.Success ? $"{parts.Groups[1]}  ·  第 {parts.Groups[2]} 集" : name;
                    var info = parts.Success ? parts.Groups[3].Value.Replace("-", "  ·  ") : f.LastWriteTime.ToString("yyyy-MM-dd");
                    return new Hit(title, $"{info}  ·  {f.Length / 1048576.0:F1} MB", "▶  本地播放", File: f.FullName);
                }).ToArray();
            LocalHits.ItemsSource = hits;
            LocalState.Text = $"{hits.Length} 个文件  ·  按文件名匹配";
            LocalState.ToolTip = folder;
        }
        catch (Exception ex)
        {
            if (files == localFiles) { LocalState.Text = "保存目录暂不可用"; LocalState.ToolTip = ex.Message; }
        }
    }

    // ponytail: 复用随应用发布的静态表格，只解析由本项目生成的 XML 兼容表体。
    static IEnumerable<Hit> ReadSnapshot()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "YouTube找剧.html"));
        var body = XElement.Parse(html[html.IndexOf("<tbody>", StringComparison.Ordinal)..html.IndexOf("</tbody>", StringComparison.Ordinal)] + "</tbody>");
        foreach (var row in body.Elements("tr"))
        {
            var c = row.Elements("td").ToArray();
            if (c.Length != 6 || c[4].Element("a") is not XElement link) continue;
            var video = Regex.Match((string?)link.Attribute("href") ?? "", @"^https://www\.youtube\.com/watch\?v=([\w-]{11})$");
            if (!video.Success) continue;
            yield return new Hit(c[1].Element("a")!.Value, $"{c[1].Element("small")?.Value}\n{c[2].Value} · {c[3].Value}",
                $"{link.Value}   {c[4].Element("small")?.Value}", Video: video.Groups[1].Value);
        }
    }

    void ShowTube(IEnumerable<Hit> live, string status = "")
    {
        TubeHits.ItemsSource = null;
        if (!EnableTube.IsChecked) { TubeState.Text = "已在站源管理中关闭"; return; }
        string term = Term;
        try { snapshot ??= ReadSnapshot().ToArray(); }
        catch (Exception) { status += "  ·  对照表不可用"; }
        var known = (snapshot ?? []).Where(h => term.Length > 0 && (KeyText(h.Title).Contains(term) ||
            KeyText(h.Note.Split('\n')[0]).Contains(term))).ToArray();
        var hits = known.Concat(live).DistinctBy(h => h.Video).ToArray();
        TubeHits.ItemsSource = hits;
        TubeState.Text = $"对照表 {known.Length} 条" + status + "\n候选需核对版本，点击在浏览器打开";
    }

    async void SearchOnline(object sender, RoutedEventArgs e) => await RunSearch();

    async Task RunSearch()
    {
        if (Term.Length == 0) { Query.Focus(); return; }
        search?.Cancel();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        search = request;
        localFiles = null;
        localUpdate = ShowLocal();
        SearchHint.Text = "正在查询已启用的来源…";
        await Task.WhenAll(SearchRank(request), SearchTube(request));
        if (search == request)
        {
            search = null;
            SearchHint.Text = "红果按剧名搜索，YouTube 仅列候选，本地按文件名匹配";
        }
    }

    async void NextResults(object sender, RoutedEventArgs e)
    {
        if (search != null || nextSearch.Length == 0) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        search = request;
        await SearchRank(request, true);
        if (search == request) search = null;
    }

    async Task SearchRank(CancellationTokenSource request, bool more = false)
    {
        if (!EnableRank.IsChecked) return;
        ShowRed("  ·  正在搜索…");
        MoreSearch.Visibility = Visibility.Collapsed;
        try
        {
            var page = await BrowsePage(true, Query.Text.Trim(), more ? nextSearch : "", request.Token);
            if (search != request || !EnableRank.IsChecked) return;
            found = (more ? found.Concat(page.items) : page.items).DistinctBy(s => s.seriesId).ToArray();
            nextSearch = page.next;
            ShowRed();
        }
        catch (Exception)
        {
            if (search == request) ShowRed("  ·  在线查询失败，保留已有结果");
        }
        if (search == request && nextSearch.Length > 0) MoreSearch.Visibility = Visibility.Visible;
    }

    async Task SearchTube(CancellationTokenSource request)
    {
        if (!EnableTube.IsChecked) return;
        ShowTube([], "  ·  正在查找同名视频…");
        try
        {
            var html = await YouTube.GetStringAsync(TubeUrl, request.Token);
            if (search != request || !EnableTube.IsChecked) return;
            var live = Videos(html, Term).ToArray();
            ShowTube(live, $"  ·  在线标题匹配 {live.Length} 条（未核实）");
        }
        catch (Exception)
        {
            if (search == request) ShowTube([], "  ·  在线查询失败，可用下方网页搜索");
        }
    }

    // ponytail: 仅匹配公开搜索首屏的标题，页面改版时仍可用对照表和浏览器。
    static IEnumerable<Hit> Videos(string html, string term)
    {
        var sections = Page(html, "var ytInitialData = ").GetProperty("contents").GetProperty("twoColumnSearchResultsRenderer")
            .GetProperty("primaryContents").GetProperty("sectionListRenderer").GetProperty("contents");
        foreach (var section in sections.EnumerateArray())
        {
            if (!section.TryGetProperty("itemSectionRenderer", out var group)) continue;
            foreach (var item in group.GetProperty("contents").EnumerateArray())
            {
                if (!item.TryGetProperty("videoRenderer", out var video) || !video.TryGetProperty("lengthText", out var duration)) continue;
                var id = video.GetProperty("videoId").GetString()!;
                var title = video.GetProperty("title").GetProperty("runs")[0].GetProperty("text").GetString()!;
                if (!Regex.IsMatch(id, @"^[a-zA-Z0-9_-]{11}$") || !KeyText(title).Contains(term)) continue;
                var channel = video.GetProperty("ownerText").GetProperty("runs")[0].GetProperty("text").GetString();
                var length = duration.GetProperty("simpleText").GetString()!;
                var kind = length.Count(c => c == ':') < 2 ? "不足 1 小时" : "长视频";
                yield return new Hit(title, $"{kind} · 仅标题匹配，版本待核对\n{channel}", $"{length}  ↗", Video: id);
            }
        }
    }
}
