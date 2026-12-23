using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace Guoju;

public partial class MainWindow
{
    record Episode(int Number, int Seconds, bool Linked, string Id = "", bool Playable = false)
    {
        public bool CanCheck => !Linked && Id.Length > 0 && Playable;
        public string Caption => $"第 {Number} 集" + (Seconds > 0 ? $" · {Seconds} 秒" : "") +
            (Linked ? " · 官网有链接" : CanCheck ? " · 可检查片源" : " · 仅目录");
        public string Tip => Caption + (Id.Length > 0 ? $"\n分集 ID  {Id}" : "");
    }

    CancellationTokenSource? detailRequest;
    Task detailReady = Task.CompletedTask;
    Show? currentShow;
    string channel = "热榜", nextPage = "", nextSearch = "";
    Show[] found = [];
    async Task CheckCatalog()
    {
        const string id = "7717711678774709310";
        EnableTube.IsChecked = false;
        ApplySources(EnableTube, new RoutedEventArgs());
        await LoadChannel(new Button { Tag = "漫剧" });
        if (shows.Length == 0 || channel != "漫剧") throw new InvalidDataException(Empty.Text);
        if (nextPage.Length > 0)
        {
            var cursor = nextPage;
            await LoadChannel(More);
            if (nextPage == cursor || shows.Select(s => s.seriesId).Distinct().Count() != shows.Length)
                throw new InvalidDataException("频道翻页异常");
        }
        Query.Text = "天物觉醒";
        await RunSearch();
        if (!found.Any(s => s.seriesId == id)) throw new InvalidDataException(RedState.Text);
        await Capture("catalog-search.png");
        if (nextSearch.Length > 0)
        {
            using var next = new CancellationTokenSource();
            search = next;
            var cursor = nextSearch;
            await SearchRank(next, true);
            search = null;
            if (nextSearch == cursor) throw new InvalidDataException("搜索翻页异常");
        }
        var hit = RedHits.Items.Cast<Hit>().First(h => h.Drama?.seriesId == id);
        OpenResult(new Button { DataContext = hit }, new RoutedEventArgs());
        await detailReady;
        var all = Episodes.Items.Cast<Episode>().ToArray();
        if (!all.Select(ep => ep.Number).SequenceEqual(Enumerable.Range(1, 1000))
            || all.Any(ep => ep.Id.Length == 0) || all.Select(ep => ep.Id).Distinct().Count() != 1000
            || all.Where(ep => ep.Number is 4 or 100 or 500 or 1000).Any(ep => ep.Seconds <= 0))
            throw new InvalidDataException(CatalogState.Text);
        Episodes.SelectedItem = all[3];
        if (all[3].Id != "7717711685695310910" || !Save.IsEnabled || Watch.IsEnabled)
            throw new InvalidDataException(Summary.Text);
        if (Environment.GetCommandLineArgs().Contains("--check-four"))
        {
            await ExportSelected();
            if (selection.Length != 1 || selection[0] != all[3] || saved == null || !File.Exists(saved) ||
                pending.Count != 0 || !Tasks.Items[0].ToString()!.Contains("解密"))
                throw new InvalidDataException(string.Join(" / ", Tasks.Items.Cast<string>()));
            var decrypted = await Inspect(saved, default);
            if (Math.Abs(decrypted.duration - all[3].Seconds) > 1)
                throw new InvalidDataException($"第 4 集解密时长不符：{decrypted.duration} 秒");
            await Capture("episode-4.png");
            CloseDownload(this, new RoutedEventArgs());
        }
        BeginAt.Text = "996";
        EndAt.Text = "1000";
        ChooseRange(this, new RoutedEventArgs());
        if (Episodes.SelectedItems.Count != 5 || Save.IsEnabled) throw new InvalidDataException(Summary.Text);
        await Capture("catalog-end.png");
        BeginAt.Text = "1";
        EndAt.Text = "3";
        ChooseRange(this, new RoutedEventArgs());
        if (!Save.IsEnabled || Episodes.SelectedItems.Count != 3) throw new InvalidDataException(Summary.Text);
        MergeAfter.IsChecked = Environment.GetCommandLineArgs().Contains("--merge");
        await Capture("catalog.png");
        if (Environment.GetCommandLineArgs().Contains("--batch"))
        {
            var job = ExportSelected();
            CloseDownload(this, new RoutedEventArgs());
            if (!Browse.IsEnabled || Downloads.IsVisible) throw new InvalidDataException("下载窗口未收起");
            await job;
            if (pending.Count != 0 || selection.Length != 3 || saved == null)
                throw new InvalidDataException(string.Join(" / ", Tasks.Items.Cast<string>()));
            if (MergeAfter.IsChecked == true && (MergePending || !saved.Contains("第01-03集-合并") || !File.Exists(saved)))
                throw new InvalidDataException(Status.Text);
            ViewTasks(this, new RoutedEventArgs());
            await Capture("batch.png");
        }
    }

    static Task<JsonElement> Catalog(CancellationToken token, params string[] args) =>
        RunTool("ohg.exe", token, [..args, "--json"]);

    static async Task<JsonElement> RunTool(string name, CancellationToken token, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Catalog", name))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment["OHG_CONFIG_DIR"] = Path.Combine(StateDir, "Catalog");
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        using var tool = Process.Start(start)!;
        using var stop = timeout.Token.Register(() => Kill(tool));
        var errors = tool.StandardError.ReadToEndAsync();
        var json = await tool.StandardOutput.ReadToEndAsync();
        await tool.WaitForExitAsync();
        await errors;
        timeout.Token.ThrowIfCancellationRequested();
        if (tool.ExitCode != 0) throw new InvalidDataException("红果查询暂不可用，请稍后重试。");
        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    static string Field(JsonElement item, string key) =>
        item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static string Poster(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" ? uri.AbsoluteUri : "";

    static async Task<(Show[] items, string next)> BrowsePage(bool isSearch, string text, string cursor, CancellationToken token)
    {
        if (text.StartsWith('-')) throw new InvalidDataException("请使用剧名查询。");
        string[] args = isSearch ? ["search", text, "--tab", "剧集"] : ["discover", "--channel", text];
        if (cursor != "") args = [..args, "--cursor", cursor];
        var page = await Catalog(token, args);
        var result = new List<Show>();
        foreach (var item in page.GetProperty("items").EnumerateArray())
        {
            string id = Field(item, "id"), title = Field(item, "title");
            if (!Regex.IsMatch(id, @"^[0-9]{10,24}$") || title.Length == 0) continue;
            int count = item.TryGetProperty("episode_count", out var n) && n.TryGetInt32(out int c) ? c : 0;
            result.Add(new Show(result.Count + 1, id, title, Poster(Field(item, "cover_url")),
                count > 0 ? $"全 {count} 集" : "查看目录", [], count, [], Field(item, "description")));
        }
        string next = Field(page, "cursor");
        return (result.ToArray(), next != cursor && page.GetProperty("has_more").GetBoolean() ? next : "");
    }

    static async Task<Show> WithLinks(Show show, CancellationToken token)
    {
        if (show.episodeVids.Length != 0) return show;
        var page = Page(await Http.GetStringAsync("https://hongguoduanju.com/detail?series_id=" + show.seriesId, token));
        var data = page.GetProperty("seriesDetail");
        if (Field(data, "series_id") != show.seriesId) throw new InvalidDataException();
        var ids = data.GetProperty("vid_list").Deserialize<string[]>() ?? [];
        if (ids.Any(id => !Regex.IsMatch(id, @"^[\w-]+$"))) throw new InvalidDataException();
        return show with { episodeVids = ids, cover = Poster(Field(data, "series_cover")),
            description = Field(data, "series_intro"), episodeCount = data.GetProperty("episode_cnt").GetInt32(),
            tags = data.GetProperty("tags").Deserialize<string[]>() ?? [] };
    }

    async Task LoadDetail(Show show)
    {
        using var request = new CancellationTokenSource();
        detailRequest = request;
        currentShow = show;
        Detail.DataContext = show;
        ShowEpisodes(show, []);
        CatalogState.Text = "正在读取完整目录…";
        using var webTimeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        webTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        var web = WithLinks(show, webTimeout.Token);
        var list = Catalog(request.Token, "episodes", show.seriesId);
        try
        {
            try { show = await web; }
            catch (Exception) { /* 官网不可用时保留独立目录。 */ }
            if (!request.IsCancellationRequested)
            {
                currentShow = show;
                Detail.DataContext = show;
                if (Episodes.Items.Count == 0 && show.episodeVids.Length > 0)
                {
                    ShowEpisodes(show, []);
                    CatalogState.Text = "已获取官网链接，正在读取完整目录…";
                }
            }
            var data = await list;
            if (request.IsCancellationRequested) return;
            var items = new Dictionary<int,Episode>();
            var ids = new HashSet<string>();
            foreach (var ep in data.GetProperty("items").EnumerateArray())
            {
                int number = ep.GetProperty("number").GetInt32();
                string id = Field(ep, "id");
                if (Field(ep, "series_id") != show.seriesId || number < 1 ||
                    !Regex.IsMatch(id, @"\A[0-9]{10,24}\z") || !ids.Add(id)) continue;
                int seconds = ep.TryGetProperty("duration_seconds", out var sec) && sec.TryGetInt32(out int s) ? s : 0;
                items.TryAdd(number, new Episode(number, seconds, number <= show.episodeVids.Length, id,
                    ep.TryGetProperty("playable", out var flag) && flag.ValueKind == JsonValueKind.True));
            }
            if (items.Count == 0) throw new InvalidDataException();
            ShowEpisodes(show, items);
        }
        catch (Exception)
        {
            if (request.IsCancellationRequested) return;
            ShowEpisodes(show, []);
            CatalogState.Text = $"目录暂不可用 · 官网链接 {show.episodeVids.Length} 集";
        }
        finally
        {
            if (detailRequest == request) detailRequest = null;
        }
    }

    void ShowEpisodes(Show show, Dictionary<int,Episode> catalog)
    {
        var selected = Episodes.SelectedItems.Cast<Episode>().Select(e => e.Number).ToHashSet();
        var items = catalog.Keys.Union(Enumerable.Range(1, show.episodeVids.Length)).Order()
            .Select(n => catalog.GetValueOrDefault(n) ?? new Episode(n, 0, true)).ToArray();
        Episodes.ItemsSource = items;
        if (Multiple.IsChecked == true)
        {
            foreach (var item in items.Where(ep => selected.Contains(ep.Number))) Episodes.SelectedItems.Add(item);
        }
        else Episodes.SelectedItem = items.FirstOrDefault(ep => selected.Contains(ep.Number)) ?? items.FirstOrDefault();
        if (Episodes.SelectedItem != null) Episodes.ScrollIntoView(Episodes.SelectedItem);
        All.IsEnabled = show.episodeVids.Length > 0;
        CatalogState.Text = $"目录 {items.Length} 集  ·  官网链接 {show.episodeVids.Length} 集";
        if (catalog.Count == 0 || EndAt.Text == "") EndAt.Text = Math.Max(1, show.episodeVids.Length).ToString();
        UpdateSelection();
    }

    void ChooseRange(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(BeginAt.Text, out int first) || !int.TryParse(EndAt.Text, out int last)
            || first < 1 || last < first || Episodes.Items.Count == 0 || last > ((Episode)Episodes.Items[Episodes.Items.Count-1]).Number)
        { Summary.Text = "请输入目录范围内的起止集数，起始集不能大于结束集。"; return; }
        var range = Episodes.Items.Cast<Episode>().Where(ep => ep.Number >= first && ep.Number <= last).ToArray();
        if (range.Length == 0) { Summary.Text = "这一段暂无分集记录。"; return; }
        SelectMany(range);
    }

    void SelectMany(Episode[] items)
    {
        Multiple.IsChecked = true;
        Episodes.SelectionMode = SelectionMode.Multiple;
        if (items.Length == Episodes.Items.Count) Episodes.SelectAll();
        else
        {
            Episodes.UnselectAll();
            foreach (var ep in items) Episodes.SelectedItems.Add(ep);
        }
        if (items.Length > 0) Episodes.ScrollIntoView(items.Length <= 12 ? items[^1] : items[0]);
    }

    void UpdateSelection()
    {
        var selected = Episodes.SelectedItems.Cast<Episode>().ToArray();
        int linked = selected.Count(e => e.Linked);
        MergeOptions.Visibility = linked >= 2 && linked == selected.Length ? Visibility.Visible : Visibility.Collapsed;
        Watch.IsEnabled = selected.FirstOrDefault()?.Linked == true;
        bool checkOne = selected is [{ CanCheck: true }];
        Save.IsEnabled = linked > 0 || checkOne;
        Save.Content = checkOne ? "检查并下载本集" : linked == 0 ? "暂无可用链接" : $"下载有链接的 {linked} 集";
        Summary.Text = checkOne ? selected[0].Caption + "，仅保存公开单文件，内容受保护时停止。" :
            selected.Length == 1 ? selected[0].Caption + (linked == 0 ? "，暂无公开 MP4 链接。" : "，保存后核对音视频。") :
            $"选中 {selected.Length} 集，官网有链接 {linked} 集。" + (linked < selected.Length ? "其他集请单选检查片源。" : "");
    }
}
