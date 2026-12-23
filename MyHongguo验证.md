# MyHongguo 上游验证与 playback.exe 构建

果剧的播放查询和受保护分集密钥解包复用 [MyHongguo 提交 f882c9a](https://github.com/jayyyy128/MyHongguo/tree/f882c9a3a7006d1910e2c3362dafcf10adec2895) 固定版本的 openhongguo SDK。上游源码、Go 工具链和验证快照不随本仓库提交；下文提到的 `obj/upstream` 只是本地临时检出目录，需要时自行准备。当前下载、续传、解密、合并和自检流程见 [下载交接](下载交接.md)。

## 上游验证记录

- 在 Windows x64 上使用 Go 1.27.5 验证；`go mod verify` 通过，上游应用构建信息的提交与检出版本一致（`vcs.modified=false`）。
- [项目许可证](https://github.com/jayyyy128/MyHongguo/blob/f882c9a3a7006d1910e2c3362dafcf10adec2895/LICENSE) 为 Apache-2.0，README 另有学习研究用途声明。实际编入的 openhongguo 分支为 `cb2a78aaa519`，许可证为 Apache-2.0；mygo 分支为 `3fb9ee1416fc`，许可证为 MIT。核验范围限于主项目和这两个被替换的依赖。
- 通过独立测试调用原项目的搜索和分集列表方法，用临时目录存放匿名状态。两次搜索“天物觉醒”的首批结果分别为 5 条和 6 条，均命中目标剧 `7717711678774709310`。两次查询的分集号 1 至 1000 连续，1000 个分集 ID 唯一，并与果剧 V5 获取的目录逐集一致。
- 原项目返回的目录时长样例：第 4 集 61 秒、第 100 集 51 秒、第 500 集 45 秒、第 1000 集 93 秒。
- 上游的分组、FFmpeg 合并、分组输入和慢速来源四项测试通过。上轮未测试上述四集的实际播放或 MP4 导出。

## 单集查询与解密

- 果剧在下载任务中保留分集 ID 和目录时长。单选没有官网链接、目录允许播放的分集时，点击「检查并下载本集」会调用 [Playback.go](Playback.go)，由固定版本的 SDK 查询播放信息。批量任务仍限官网有链接的分集。
- V6：第 4 集 ID 为 `7717711685695310910`，目录时长 61 秒。SDK 返回内容受保护，当时未生成 MP4，其他分集未验证。
- V7：[Playback.go](Playback.go) 在 `ResolvePlayback` 返回 `ErrDRMProtected` 后调用 `sdk.ContentKey`，从 `KeyMaterial` 解包内容密钥，和单文件流地址一起交给果剧；[Downloads.cs](Downloads.cs) 的 `SaveProtected` 用 FFmpeg `-decryption_key` 解密为普通 MP4。第 4 集实测产物 61.13 秒、1920×1080、HEVC/AAC，完整解码通过。
- 解密只接受 `cenc-aes-ctr` 单文件流；DASH/HLS 分段、其他加密方案、取不到密钥或流地址时停止，不自动重试。其他分集能否通过查询路径取得单文件流仍需分别确认。

## 重新构建 playback.exe

需要 Go 1.27.5 与 MyHongguo f882c9a 源码（其 `go.mod` 将 openhongguo 替换为 `github.com/margbug01/openhongguo v0.4.2-0.20261202073047-cb2a78aaa519`）。仓库已随附构建好的 `Catalog/playback.exe`，只有修改 [Playback.go](Playback.go) 或升级 SDK 时才需要重建。

```powershell
# 假设上游检出在 obj/upstream/MyHongguo，Go 工具链在 obj/upstream/go
$u = (Resolve-Path .\obj\upstream).Path
$env:GOROOT = "$u\go"
$env:GOPATH = "$u\gopath"
$env:GOCACHE = "$u\cache"
$env:GOWORK = 'off'
& "$u\go\bin\go.exe" build -C "$u\MyHongguo" -mod=readonly -trimpath -ldflags '-s -w' -o ..\..\..\Catalog\playback.exe ..\..\..\Playback.go
if ($LASTEXITCODE) { throw 'Go build failed' }
```

构建完成后重新发布桌面程序，并按下文自检。密钥只经标准输出传给父进程，不写入日志、配置或测试材料。

## 复检

```powershell
dotnet publish .\Hongguo.csproj -c Release -o .\obj\v7-check
foreach ($flags in '--check-catalog --check-four --batch') {
    $check = Start-Process .\obj\v7-check\果剧.exe -ArgumentList $flags -WindowStyle Hidden -PassThru -Wait
    if ($check.ExitCode) { Get-Content .\obj\v7-check\local-error.txt -Encoding UTF8; throw 'Check failed' }
}
```

`--check-four` 断言第 4 集能解密导出且时长匹配；若平台调整可用性需重新核实。
