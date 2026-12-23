# 果剧

红果短剧的非官方 Windows 桌面助手，基于 WPF / .NET 10。支持剧集目录与搜索、公开 MP4 下载、HTTP 断点续传、受保护分集的本地解密、FFmpeg 合并和本地播放。

![界面预览](docs/screenshot.png)

## 功能

- **目录与搜索**：红果热播榜、频道浏览、剧名搜索、分集目录（保留分集 ID、目录时长和官网链接）
- **下载**：官方公开链接的批量下载；无官网链接的单集可「检查并下载本集」；HTTPS 直链或 YouTube 单条视频链接
- **续传**：保存目录 `.guoju` 缓存，支持 Range / If-Range / 206 / 强 ETag 校验；YouTube 使用 yt-dlp 续传缓存
- **受保护分集解密**：对 `cenc-aes-ctr` 单文件流，通过 openhongguo SDK 的 `sdk.ContentKey` 解包内容密钥，FFmpeg 以 `-decryption_key` 解密为普通 MP4
- **合并**：连续分集按 2–20 集分组，优先流复制，失败回退 H.264/AAC 转码，FFprobe 校验后发布
- **本地剧库**：本地 MP4 搜索与播放、播放进度记忆、上一集/下一集
- **自检**：`--check-link`、`--check-catalog`、`--check-four`、`--check`、`--check-local`

![第 4 集解密导出](docs/decrypt.png)

## 下载

已构建的 Windows x64 便携包见 [Releases](https://github.com/2973873423/guoju/releases/latest)。

## 运行环境

- Windows 10 / 11 x64
- .NET 10 Desktop Runtime（运行发布版）或 .NET 10 SDK（源码构建）
- `ffmpeg.exe`、`ffprobe.exe` 在 `PATH` 中（解密、校验、合并需要）
- YouTube 下载需要 `yt-dlp.exe` 在 `PATH` 中
- 仓库内的 `Catalog/ohg.exe`、`Catalog/playback.exe` 已随源码提供，第三方许可证见 [`Catalog/`](Catalog)

## 构建

```powershell
dotnet publish .\Hongguo.csproj -c Release -o .\dist
```

或直接发布已构建的 `桌面版\果剧.exe`。首次还原依赖需要联网。

`playback.exe` 的源码是 [Playback.go](Playback.go)，它依赖 MyHongguo 固定版本的 openhongguo SDK；重新编译方法见 [MyHongguo验证.md](MyHongguo验证.md)。

## 使用

1. 运行 `果剧.exe`（或 `dist\果剧.exe`）。
2. 首页选择剧集和分集区间。有官网链接的集数可批量下载；无链接的可单选后点「检查并下载本集」。
3. 「链接下载」接受 HTTPS 视频直链或 YouTube 单条视频链接。
4. 「本地剧库」读取当前保存目录顶层的 MP4。

下载的文件默认保存到程序目录下的 `导出`，可在「更改目录」中修改。

## 已知限制

- 批量任务只处理官网提供公开链接的分集；其他分集需要逐集检查。目录中其余集数的可导出性尚未全部确认。
- 解密仅支持 `cenc-aes-ctr` 单文件流；DASH/HLS 分段、其他加密方案、取不到密钥或流地址时停止，不自动重试。
- 下载队列和合并进度不跨进程保存；HTTP 续传依赖 `.guoju` 缓存和强 ETag。
- YouTube 候选仅按首屏标题匹配，版本需人工核对；在线续传尚未实测。
- 本地播放依赖系统 `MediaElement` 解码器；直链下载的非 H.264/AAC 文件可能无法播放。
- 独立 `ffmpeg.exe`、`ffprobe.exe`、`yt-dlp.exe` 不随仓库提供。

## 文档

- [下载交接](下载交接.md)：下载、续传、解密、合并和自检流程
- [MyHongguo 验证](MyHongguo验证.md)：上游参考项目、SDK 版本与验证记录
- [Catalog 来源](Catalog/来源.txt)：随包工具的来源与许可证

## 来源与许可

本项目参考并复用了 [MyHongguo](https://github.com/jayyyy128/MyHongguo/tree/f882c9a3a7006d1910e2c3362dafcf10adec2895) 的分组、合并与播放查询思路，使用 [openhongguo](https://github.com/margbug01/openhongguo/tree/cb2a78aaa519) 的 SDK（Apache-2.0）。相关许可证保留在 [Catalog](Catalog) 中。本项目与红果平台无关；下载和使用内容时请遵守平台条款与版权要求。
