using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace Guoju;

public partial class MainWindow
{
    static readonly HttpClient Direct = new(new HttpClientHandler { UseCookies = false, MaxAutomaticRedirections = 5 });
    // Media URLs reject the site Referer that the page/API client sends; keep a
    // separate client without it and no overall timeout for large transfers.
    static readonly HttpClient Media = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    readonly List<int> pending = [];
    Show? source;
    Episode[] selection = [];
    int row;
    int mergeEvery, nextMerge;
    (string path, double duration)[] parts = [];
    bool MergePending => mergeEvery > 0 && nextMerge + 1 < selection.Length;
    sealed class ProtectedEpisodeException() : Exception("内容受保护，未能取得可用的内容密钥，未保存 MP4。");

    async Task CheckLink()
    {
        ShowLink(this, new RoutedEventArgs());
        await CheckResume();
        Address.Text = "https://www.w3schools.com/html/mov_bbb.mp4";
        FileTitle.Text = "BBB 直链测试";
        await RunBatch();
        if (saved == null || !File.Exists(saved)) throw new InvalidDataException(Tasks.Items[0].ToString());
        await Capture("link.png");
        Address.Text = "https://www.youtube.com/watch?v=bad";
        await RunBatch();
        if (pending.Count != 1 || !Start.IsEnabled || saved != null) throw new InvalidDataException("未保留失败任务");
        Address.Text = "https://www.w3schools.com/html/mov_bbb.mp4";
        var task = RunBatch();
        StopDownload(this, new RoutedEventArgs());
        await task;
        if (pending.Count != 1 || !Start.IsEnabled || saved != null) throw new InvalidDataException("取消失败");
    }

    void ShowLink(object sender, RoutedEventArgs e)
    {
        if (exporting) { ViewTasks(sender, e); return; }
        var hit = (sender as Button)?.DataContext as Hit;
        source = null;
        mergeEvery = 0;
        selection = [new Episode(0, 0, false)];
        Address.Text = hit?.Video == null ? "" : "https://www.youtube.com/watch?v=" + hit.Video;
        FileTitle.Text = hit == null ? "" : Clean(hit.Title);
        ShowDownload();
        Address.Focus();
    }

    void Export(object sender, RoutedEventArgs e) => _ = ExportSelected();

    async Task ExportSelected()
    {
        if (exporting) { ViewTasks(this, new RoutedEventArgs()); return; }
        if (currentShow == null) return;
        var selected = Episodes.SelectedItems.Cast<Episode>().ToArray();
        if (selected is not [{ CanCheck: true }]) selected = selected.Where(ep => ep.Linked).OrderBy(ep => ep.Number).ToArray();
        if (selected.Length == 0) return;
        int per = 0;
        if (MergeOptions.IsVisible && MergeAfter.IsChecked == true)
        {
            if (selected[^1].Number - selected[0].Number + 1 != selected.Length)
            { Summary.Text = "合并需要连续的集数，请改选区间或取消合并。"; return; }
            if (!int.TryParse(MergeCount.Text, out per) || per is < 2 or > 20)
            { Summary.Text = "每组合并集数请填写 2 至 20。"; return; }
        }
        mergeEvery = per;
        source = currentShow;
        selection = selected;
        ShowDownload();
        await RunBatch();
    }

    void ViewTasks(object sender, RoutedEventArgs e)
    {
        Browse.IsEnabled = false;
        Downloads.Visibility = Visibility.Visible;
    }

    void HideTasks(object sender, RoutedEventArgs e)
    {
        Browse.IsEnabled = true;
        Downloads.Visibility = Visibility.Collapsed;
    }

    void ShowDownload()
    {
        ViewQueue.Visibility = Visibility.Visible;
        Browse.IsEnabled = false;
        Downloads.Visibility = Visibility.Visible;
        LinkForm.Visibility = source == null ? Visibility.Visible : Visibility.Collapsed;
        DownloadTitle.Text = source == null ? "链接下载" : $"《{source.title}》  ·  {selection.Length} 集";
        Destination.Text = Output;
        Prepare();
    }

    void CloseDownload(object sender, RoutedEventArgs e)
    {
        HideTasks(sender, e);
        if (Results.IsVisible) localUpdate = ShowLocal();
    }

    void LinkChanged(object sender, TextChangedEventArgs e)
    {
        if (Downloads.IsVisible && !exporting) Prepare();
    }

    void Prepare()
    {
        nextMerge = 0;
        parts = new (string, double)[selection.Length];
        pending.Clear();
        Tasks.Items.Clear();
        for (int i = 0; i < selection.Length; i++)
        {
            pending.Add(i);
            Tasks.Items.Add(Label(i) + "等待下载");
        }
        saved = null;
        Play.Visibility = Visibility.Collapsed;
        Start.Visibility = Visibility.Visible;
        Start.IsEnabled = source != null || !string.IsNullOrWhiteSpace(Address.Text);
        ViewQueue.Content = "下载任务";
        Start.Content = "开始下载";
        Status.Text = source == null ? "同一保存目录下重新提交相同链接，片源支持时自动续传。" : "按集下载，失败后可单独重试。";
    }

    string Label(int i) => source == null ? "MP4    " : $"第 {selection[i].Number:D2} 集    ";
    void StartDownload(object sender, RoutedEventArgs e) => _ = RunBatch();
    void StopDownload(object sender, RoutedEventArgs e) => batch?.Cancel();

    async Task RunBatch()
    {
        if (exporting || pending.Count == 0 && !MergePending) return;
        using var cancellation = new CancellationTokenSource();
        batch = cancellation;
        var token = batch.Token;
        bool blocked = false;
        string? mergeStatus = null;
        Choose.IsEnabled = ChangeDir.IsEnabled = LinkForm.IsEnabled = false;
        Dismiss.Content = "后台下载";
        Start.Visibility = Play.Visibility = Visibility.Collapsed;
        Stop.Visibility = Transfer.Visibility = Visibility.Visible;
        try
        {
            // ponytail: 串行处理以限制带宽和解码开销，单集失败不阻塞后续集。
            foreach (var i in pending.ToArray())
            {
                row = i;
                ViewQueue.Content = $"下载 {i+1}/{selection.Length}";
                Transfer.IsIndeterminate = true;
                Status.Text = $"{i + 1} / {selection.Length}   ·   正在检查文件和下载地址…";
                SetTask("检查中");
                try
                {
                    Directory.CreateDirectory(Output);
                    Task<(string path, string message, double verified)> Fetch() => source == null
                        ? DownloadLink(token) : Download(source, selection[i], token);
                    (string path, string message, double verified) result;
                    try { result = await Fetch(); }
                    catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or HttpIOException or HttpRequestException
                        { StatusCode: null or System.Net.HttpStatusCode.RequestTimeout or >= System.Net.HttpStatusCode.InternalServerError })
                    {
                        SetTask("连接中断，正在重试一次…");
                        await Task.Delay(1000, token);
                        result = await Fetch();
                    }
                    pending.Remove(i);
                    saved = result.path;
                    parts[i] = (result.path, result.verified);
                    localFiles = null;
                    SetTask(result.message);
                }
                catch (Exception) when (token.IsCancellationRequested) { SetTask("已取消"); break; }
                catch (ProtectedEpisodeException ex)
                {
                    blocked = true;
                    SetTask(ex.Message);
                }
                catch (Exception ex)
                {
                    SetTask("失败  ·  " + (ex is OperationCanceledException ? "连接超时" : ex.Message));
                }
                if (token.IsCancellationRequested) break;
            }
            if (pending.Count == 0 && MergePending)
            {
                Transfer.IsIndeterminate = true;
                ViewQueue.Content = "合并中";
                Stop.Content = "取消合并";
                try { mergeStatus = await MergeGroups(token); }
                catch (Exception) when (token.IsCancellationRequested) { mergeStatus = "已取消合并，原分集已保留。"; }
                catch (Exception ex) { mergeStatus = "合并失败，原分集已保留。" + ex.Message; }
            }
        }
        finally
        {
            batch = null;
            Stop.Content = "取消下载";
            Stop.Visibility = Transfer.Visibility = Visibility.Collapsed;
            Choose.IsEnabled = ChangeDir.IsEnabled = LinkForm.IsEnabled = true;
            Dismiss.Content = "关闭";
            bool retryMerge = pending.Count == 0 && MergePending;
            ViewQueue.Content = blocked ? "下载已停止" : retryMerge ? "合并未完成" : pending.Count == 0 ? "下载完成" : $"未完成 {pending.Count}";
            Start.Visibility = blocked ? Visibility.Collapsed : Visibility.Visible;
            Start.IsEnabled = !blocked && (pending.Count > 0 || retryMerge);
            Start.Content = retryMerge ? "重试合并" : pending.Count == 0 ? "已完成" : token.IsCancellationRequested ? "继续下载" : "重试失败任务";
            if (saved != null) Play.Visibility = Visibility.Visible;
            Status.Text = mergeStatus ?? (blocked ? "未保存文件。关闭后可用「跨站找本剧」查找其他来源。" :
                pending.Count == 0 ? $"已处理 {selection.Length} 项，点击打开目录查看 MP4。" :
                $"已处理 {selection.Length - pending.Count} 项，{pending.Count} 项未完成。片源支持时自动续传。" + (MergePending ? "补齐后继续合并。" : ""));
            if (source != null && source.seriesId == currentShow?.seriesId)
                Summary.Text = selection.Length == 1 && Equals(Episodes.SelectedItem, selection[0])
                    ? Tasks.Items[0].ToString() : Status.Text;
            if (Results.IsVisible) localUpdate = ShowLocal();
        }
    }

    void SetTask(string text)
    {
        Tasks.Items[row] = Label(row) + text;
        Tasks.ScrollIntoView(Tasks.Items[row]);
    }

    static string Clean(string text)
    {
        var name = string.Join("_", text.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        if (name.Length > 90) name = name[..(char.IsHighSurrogate(name[89]) ? 89 : 90)];
        return name;
    }

    static string? VideoId(Uri uri)
    {
        var path = uri.AbsolutePath;
        string? id = uri.IdnHost switch
        {
            "youtu.be" => path.Trim('/'),
            "www.youtube.com" or "youtube.com" or "m.youtube.com" => path == "/watch"
                ? Regex.Match(uri.Query, @"[?&]v=([^&]+)").Groups[1].Value
                : Regex.Match(path, @"^/(?:shorts|embed|live)/([^/]+)/?$").Groups[1].Value,
            _ => null
        };
        if (id != null && !Regex.IsMatch(id, @"^[a-zA-Z0-9_-]{11}$"))
            throw new InvalidDataException("请填写单条 YouTube 视频链接。");
        return id;
    }

    Task<(string, string, double)> DownloadLink(CancellationToken token)
    {
        if (!Uri.TryCreate(Address.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.IsLoopback || !uri.IsDefaultPort)
            throw new InvalidDataException("请输入有效的 HTTPS 直链或 YouTube 单条视频链接。");
        var id = VideoId(uri);
        if (id != null && !EnableTube.IsChecked) throw new InvalidDataException("请先在站源管理中启用 YouTube。");
        string name = Clean(FileTitle.Text.Trim());
        if (name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0) name = id ?? Clean(Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath)));
        if (name.Length == 0) name = "视频";
        return SaveMedia(uri, "《" + name + "》", 0, true, token);
    }

    async Task<(string path, string message, double verified)> SaveMedia(Uri uri, string prefix, double expected, bool link, CancellationToken token)
    {
        string tmp = Path.Combine(Output, Path.GetRandomFileName() + ".part");
        try
        {
            if (link && VideoId(uri) is string id) await YouTubeFile(id, tmp, token);
            else await Receive(link ? Direct : Http, uri, tmp, token);
            SetTask("正在校验画面和声音…");
            Status.Text = "正在解码核对时长，大文件可能需要几分钟。";
            Transfer.IsIndeterminate = true;
            var (duration, size) = await Inspect(tmp, token);
            token.ThrowIfCancellationRequested();
            string kind = link ? "视频" : expected <= 0 ? "时长未核实" : duration < expected - .5 ? "预览" :
                Math.Abs(duration - expected) <= .5 ? "完整单集" : "时长不符";
            int seconds = selection[row].Seconds;
            if (!link && expected <= 0 && seconds > 0)
                kind = (int)duration == seconds ? "符合目录时长" : duration < seconds ? "预览" : "时长不符";
            double verified = kind is "完整单集" or "符合目录时长" ? duration : 0;
            string name = link ? prefix : $"{prefix}-{kind}-{duration:0.##}秒";
            string path = Path.Combine(Output, name + ".mp4");
            if (!link && File.Exists(path) && new FileInfo(path).Length == new FileInfo(tmp).Length)
            {
                static async Task<byte[]> Hash(string file, CancellationToken token)
                {
                    using var input = File.OpenRead(file);
                    return await SHA256.HashDataAsync(input, token);
                }
                var prior = await Hash(path, token);
                var incoming = await Hash(tmp, token);
                if (prior.SequenceEqual(incoming))
                    return (path, $"已跳过 · 文件相同  ·  {kind}  ·  {duration:0.##} 秒", verified);
            }
            return (PublishMp4(tmp, name), $"已保存{kind}  ·  {duration:0.###} 秒  ·  {size}", verified);
        }
        finally { File.Delete(tmp); }
    }

    async Task<(string path, string message, double verified)> SaveProtected(Uri video, Uri? audio, string key, string prefix, CancellationToken token)
    {
        if (!Regex.IsMatch(key, @"\A[0-9a-fA-F]{32}(?:[0-9a-fA-F]{32})?\z"))
            throw new InvalidDataException("内容密钥格式异常，未保存。");
        string enc = Path.Combine(Output, Path.GetRandomFileName() + ".enc");
        string encAudio = enc + ".audio";
        string clear = enc + ".mp4";
        try
        {
            Directory.CreateDirectory(Output);
            SetTask("正在下载受保护片源…");
            Status.Text = "正在下载受保护片源，完成后本地解密。";
            await Receive(Media, video, enc, token);
            if (audio != null)
            {
                SetTask("正在下载受保护音轨…");
                await Receive(Media, audio, encAudio, token);
            }
            token.ThrowIfCancellationRequested();
            SetTask("正在解密…");
            Status.Text = "正在用内容密钥解密，并校验音视频。";
            Transfer.IsIndeterminate = true;
            await DecryptMp4(enc, audio == null ? null : encAudio, key, clear, token);
            SetTask("正在校验画面和声音…");
            var (duration, size) = await Inspect(clear, token);
            token.ThrowIfCancellationRequested();
            int seconds = selection[row].Seconds;
            string kind = seconds <= 0 ? "时长未核实" : (int)duration == seconds ? "符合目录时长" :
                duration < seconds ? "预览" : "时长不符";
            double verified = kind is "完整单集" or "符合目录时长" ? duration : 0;
            return (PublishMp4(clear, $"{prefix}-{kind}-{duration:0.##}秒"),
                $"已解密保存{kind}  ·  {duration:0.###} 秒  ·  {size}", verified);
        }
        finally { File.Delete(enc); File.Delete(encAudio); File.Delete(clear); }
    }

    async Task DecryptMp4(string input, string? audio, string key, string output, CancellationToken token)
    {
        var start = new ProcessStartInfo("ffmpeg.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-xerror", "-n" })
            start.ArgumentList.Add(arg);
        start.ArgumentList.Add("-decryption_key");
        start.ArgumentList.Add(key);
        start.ArgumentList.Add("-i");
        start.ArgumentList.Add(input);
        if (audio != null)
        {
            start.ArgumentList.Add("-decryption_key");
            start.ArgumentList.Add(key);
            start.ArgumentList.Add("-i");
            start.ArgumentList.Add(audio);
            start.ArgumentList.Add("-map");
            start.ArgumentList.Add("0:v:0");
            start.ArgumentList.Add("-map");
            start.ArgumentList.Add("1:a:0");
        }
        else
        {
            start.ArgumentList.Add("-map");
            start.ArgumentList.Add("0:v:0");
            start.ArgumentList.Add("-map");
            start.ArgumentList.Add("0:a:0");
        }
        foreach (string arg in new[] { "-c", "copy", "-movflags", "+faststart", "-f", "mp4", output })
            start.ArgumentList.Add(arg);
        using var tool = Process.Start(start)!;
        using var cancel = token.Register(() => Kill(tool));
        string errors = await tool.StandardError.ReadToEndAsync();
        await tool.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        if (tool.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
        {
            string detail = errors.Trim();
            int line = detail.IndexOf('\n');
            if (line >= 0) detail = detail[..line];
            throw new InvalidDataException("解密失败，未保存。" + (detail.Length > 0 ? " " + detail : ""));
        }
    }

    string PublishMp4(string tmp, string name)
    {
        string path = Path.Combine(Output, name + ".mp4");
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(Output, $"{name} ({i}).mp4");
        File.Move(tmp, path);
        return path;
    }

    string CachePath(string key)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Output, ".guoju"));
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("缓存目录不能是链接。");
        return Path.Combine(dir.FullName, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    }

    async Task Receive(HttpClient client, Uri uri, string tmp, CancellationToken token)
    {
        string key = source == null ? uri.AbsoluteUri :
            $"{source.seriesId}/{selection[row].Number}/{uri.GetLeftPart(UriPartial.Path)}";
        string part = CachePath(key) + ".part", meta = part + ".etag";
        if (new FileInfo(part).LinkTarget != null || new FileInfo(meta).LinkTarget != null)
            throw new IOException("不接受指向其他文件的下载缓存。");
        using (var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete, 131072, true))
        {
            long offset = file.Length;
            EntityTagHeaderValue? tag = null;
            if (offset > 0 && new FileInfo(meta) is { Exists: true, Length: < 1024 })
                EntityTagHeaderValue.TryParse(File.ReadAllText(meta), out tag);
            if (tag is not { IsWeak: false } || tag.Tag == "*") offset = 0;
            try
            {
                await TransferFile(client, uri, file, meta, offset, tag, token);
            }
            catch
            {
                if (file.Length == 0 || !File.Exists(meta))
                {
                    File.Delete(part);
                    File.Delete(meta);
                }
                throw;
            }
            await file.FlushAsync(token);
            File.Delete(meta);
            File.Move(part, tmp);
        }
    }

    async Task TransferFile(HttpClient client, Uri uri, FileStream file, string meta,
        long offset, EntityTagHeaderValue? tag, CancellationToken token, int redirects = 0)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(TimeSpan.FromSeconds(45));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            request.Headers.IfRange = new RangeConditionHeaderValue(tag!);
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token);
        if ((client == Http || client == Media) && response.Headers.Location is Uri location &&
            response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
        {
            if (redirects >= 3) throw new InvalidDataException("视频地址重定向过多。");
            var next = MediaAddress(new Uri(uri, location).AbsoluteUri);
            response.Dispose();
            await TransferFile(client, next, file, meta, offset, tag, token, redirects + 1);
            return;
        }
        var headers = response.Content.Headers;
        var range = headers.ContentRange;
        if (offset > 0 && (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
            response.StatusCode == HttpStatusCode.PartialContent &&
            (!Equals(response.Headers.ETag, tag) ||
             range?.Unit != "bytes" || range.From != offset || range.Length is not long total ||
             total <= offset || range.To != total - 1 || headers.ContentLength is long n && n != total - offset)))
        {
            response.Dispose();
            await TransferFile(client, uri, file, meta, 0, null, token, redirects);
            return;
        }
        response.EnsureSuccessStatusCode();
        if (headers.ContentType?.MediaType == "text/html" || headers.ContentEncoding.Count > 0 ||
            !(response.StatusCode == HttpStatusCode.OK || offset > 0 && response.StatusCode == HttpStatusCode.PartialContent))
            throw new InvalidDataException("链接没有返回完整视频，请使用 MP4 文件直链。");
        if (response.StatusCode == HttpStatusCode.OK)
        {
            offset = 0;
            File.Delete(meta);
            file.SetLength(0);
            if (response.Headers.ETag is { IsWeak: false, Tag: not "*" } current)
                File.WriteAllText(meta, current.ToString());
        }
        file.Position = offset;
        var length = offset > 0 ? range!.Length : headers.ContentLength;
        using var stream = await response.Content.ReadAsStreamAsync(idle.Token);
        var buffer = new byte[131072];
        long started = Environment.TickCount64, last = 0;
        Transfer.IsIndeterminate = length is null or 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, idle.Token)) > 0)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            await file.WriteAsync(buffer.AsMemory(0, count), token);
            long now = Environment.TickCount64;
            if (now - last < 200 && file.Position != length) continue;
            last = now;
            var mb = file.Position / 1048576.0;
            Transfer.Value = length > 0 ? 100.0 * file.Position / length.Value : 0;
            double speed = (file.Position - offset) / 1048576.0 * 1000 / Math.Max(1, now-started);
            Status.Text = $"任务 {row + 1}/{selection.Length}   ·   {mb:F1} MB   ·   {speed:F1} MB/s";
            SetTask((offset > 0 ? "续传中" : "下载中") + (length > 0 ? $"   {Transfer.Value:F1}%   /   {length / 1048576.0:F1} MB" : ""));
        }
        if (length.HasValue && length != file.Position) throw new HttpRequestException("下载不完整");
    }

    static void Kill(Process tool)
    {
        try { if (!tool.HasExited) tool.Kill(true); }
        catch (InvalidOperationException) { }
    }

    async Task YouTubeFile(string id, string tmp, CancellationToken token)
    {
        var work = Directory.CreateDirectory(CachePath("youtube/" + id));
        if (work.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("缓存目录不能是链接。");
        using (var guard = File.Open(Path.Combine(work.FullName, "task.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            var start = new ProcessStartInfo("yt-dlp.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = work.FullName,
                ArgumentList = { "--ignore-config", "--continue", "--no-playlist", "--no-update", "--no-warnings", "--newline", "--encoding", "utf-8",
                    "--retries", "1", "--extractor-retries", "0", "--socket-timeout", "20", "--merge-output-format", "mp4",
                    "-f", "bv[ext=mp4][vcodec^=avc1]+ba[ext=m4a]/b[ext=mp4][vcodec^=avc1]",
                    "--progress-template", "download:%(progress._percent_str)s %(progress._speed_str)s", "-o", "video.%(ext)s",
                    "--", "https://www.youtube.com/watch?v=" + id }
            };
            SetTask("正在读取 YouTube 可用画质…");
            using var tool = Process.Start(start)!;
            using var cancel = token.Register(() => Kill(tool));
            var errors = tool.StandardError.ReadToEndAsync();
            while (await tool.StandardOutput.ReadLineAsync() is string line)
            {
                var pct = Regex.Match(line, @"^\s*(\d+(?:\.\d+)?)%");
                if (!pct.Success) continue;
                Transfer.IsIndeterminate = false;
                Transfer.Value = double.Parse(pct.Groups[1].Value, CultureInfo.InvariantCulture);
                SetTask("下载中  ·  " + line.Trim());
            }
            await tool.WaitForExitAsync();
            token.ThrowIfCancellationRequested();
            string error = await errors;
            if (tool.ExitCode != 0)
                throw new InvalidDataException(error.Contains("Sign in", StringComparison.OrdinalIgnoreCase)
                    ? "YouTube 要求登录验证，未下载。可改用授权 MP4 直链。" : "YouTube 未返回可下载的兼容音视频。");
            File.Move(Path.Combine(work.FullName, "video.mp4"), tmp);
        }
    }
}
