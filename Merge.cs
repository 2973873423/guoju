// Adapted from MyHongguo internal/app/merge.go (f882c9a, Apache-2.0).
// WPF queue, cancellable FFmpeg, verified temporary output and no overwrites.
using System.Diagnostics;
using System.IO;

namespace Guoju;

public partial class MainWindow
{
    async Task<string> MergeGroups(CancellationToken token)
    {
        int skipped = 0;
        for (; MergePending; nextMerge += mergeEvery)
        {
            token.ThrowIfCancellationRequested();
            int end = Math.Min(nextMerge + mergeEvery, selection.Length);
            string label = $"第{selection[nextMerge].Number:D2}-{selection[end - 1].Number:D2}集";
            var group = parts[nextMerge..end];
            if (group.Any(p => p.duration <= 0))
            {
                Tasks.Items.Add($"{label}  含预览或时长未核实，跳过合并");
                skipped++;
                continue;
            }
            Status.Text = $"正在合并{label}，原分集将保留。";
            string tmp = Path.Combine(Output, Path.GetRandomFileName() + ".part");
            string list = tmp + ".txt";
            try
            {
                await File.WriteAllLinesAsync(list, group.Select(p =>
                    "file '" + p.path.Replace('\\', '/').Replace("'", @"'\''") + "'"), token);
                double expected = group.Sum(p => p.duration);
                bool copied = await JoinMp4(list, tmp, expected, true, token);
                if (!copied)
                {
                    File.Delete(tmp);
                    Status.Text = $"正在将{label}转为 H.264 和 AAC 后合并…";
                    if (!await JoinMp4(list, tmp, expected, false, token))
                        throw new InvalidDataException($"{label}未通过音视频或时长校验。");
                }
                token.ThrowIfCancellationRequested();
                saved = PublishMp4(tmp, $"《{Clean(source!.title)}》{label}-合并");
                localFiles = null;
                Tasks.Items.Add($"{label}  已{(copied ? "无损" : "转码")}合并");
                Tasks.ScrollIntoView(Tasks.Items[Tasks.Items.Count - 1]);
            }
            finally { File.Delete(list); File.Delete(tmp); }
        }
        return "分集已保留。" + (skipped > 0 ? $"有 {skipped} 组未合并。" : "合并完成。") +
            (selection.Length % mergeEvery == 1 ? "末组只有 1 集，保留单集。" : "");
    }

    static async Task<bool> JoinMp4(string list, string tmp, double expected, bool copy, CancellationToken token)
    {
        var start = new ProcessStartInfo("ffmpeg.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "-nostdin", "-v", "error", "-n", "-protocol_whitelist", "file",
                "-f", "concat", "-safe", "0", "-i", list, "-map", "0:v:0", "-map", "0:a:0" }
        };
        string[] codec = copy ? ["-c", "copy"] :
            ["-xerror", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-c:a", "aac", "-b:a", "192k"];
        foreach (string arg in codec) start.ArgumentList.Add(arg);
        foreach (string arg in new[] { "-movflags", "+faststart", "-f", "mp4", tmp }) start.ArgumentList.Add(arg);
        using var tool = Process.Start(start)!;
        using var cancel = token.Register(() => Kill(tool));
        string errors = await tool.StandardError.ReadToEndAsync();
        await tool.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        if (tool.ExitCode != 0 || errors.Length != 0) return false;
        try { return Math.Abs((await Inspect(tmp, token)).duration - expected) <= 1; }
        catch (InvalidDataException) { return false; }
    }
}
