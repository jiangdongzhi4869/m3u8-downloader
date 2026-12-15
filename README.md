# m3u8dl — HLS(m3u8) 下载器（.NET 10 / WinForms）

图形界面下载器，支持 AES-128 加密、fMP4、BYTERANGE、多清晰度、直播追更、断点续传与 ffmpeg 无损转封装。

2.0 版：核心管线按真异步重写，界面只负责输入和展示。

## 界面

![主界面](preview.png)

![下载中（高级选项展开）](preview-active.png)

## 目录结构

```
M3u8dl.sln
src/
  M3u8dl.Core/   类库：HTTP、播放列表解析、下载、合并、转封装、任务编排
  M3u8dl.Gui/    WinForms 界面（发布产物）
  M3u8dl.Cli/    命令行工程（保留在源码中，默认不发布）
tests/
  M3u8dl.Tests/  控制台测试工程（本地 HTTP 服务器 + 断言，不依赖外网）
build.ps1        发布到 dist/
```

## 构建

```powershell
pwsh -File build.ps1
```

产物在 `dist\`，双击 **`m3u8dl-gui.exe`** 即可使用：

```
dist\
  m3u8dl-gui.exe               ← 双击这个
  m3u8dl-gui.dll
  m3u8dl-gui.deps.json
  m3u8dl-gui.runtimeconfig.json
  M3u8dl.Core.dll
```

需要目标机安装 **.NET 10 Desktop Runtime**（框架依赖发布，不把运行时塞进目录）。

**ffmpeg 是可选的**：把 `ffmpeg.exe` 放在软件目录（和 `m3u8dl-gui.exe` 同级）即可自动把 TS 无损转封装成 MP4；更新时直接用新 `ffmpeg.exe` 覆盖旧文件。软件目录没有时才会去 PATH 里找。

## 使用

1. 粘贴 m3u8 地址（或把链接拖进窗口），点「解析」。
2. 选清晰度；需要时填 Referer / Cookie。
3. 点「开始下载」。中断后再次开始会续传。

默认保存位置是**软件所在目录下的 `downloader` 文件夹**（启动时自动创建，即 `m3u8dl-gui.exe` 旁边的 `downloader\`），分片缓存目录 `<文件名>.parts` 也建在同一位置；下载成功后自动清理，中断则保留以便续传。

并发数默认 8，最高可调到 128；网络不稳时建议 4~8。

## 测试

```powershell
dotnet run -c Release --project tests/M3u8dl.Tests/M3u8dl.Tests.csproj
```

自带本地 HTTP 服务器，覆盖：明文 / AES-128（含密钥轮换、序列 IV、内容轮换、密钥缓存复用与预取失败降级续传）/ fMP4 / BYTERANGE（含 206）/ MAP+BYTERANGE / 选流 / 重试 / 超时 / 慢速传输 / 续传 / 本地列表 / 302 重定向 / gzip / 取消 / 输出命名 / GUI 窗体构造 / TS→MP4 转封装。

转封装测试需要 ffmpeg：把 `dist` 加进 PATH 再跑，否则该项显示 SKIP。

```powershell
$env:PATH = "$PWD\dist;$env:PATH"
dotnet run -c Release --project tests/M3u8dl.Tests/M3u8dl.Tests.csproj
```

## 设计要点

- **真异步**：`Fetcher` 全链路 `async/await`；正文按块计算空闲超时，慢速但仍在传输的流不会被误杀；限速使用异步等待。
- **单一流水线**：`DownloadJob` 负责输出规划、续传指纹、下载、合并、转封装、清理；界面只负责输入与展示。
- **输出策略集中**：`OutputPlanner` 统一决定最终扩展名、合并中间文件与是否转封装。
- **可测**：核心层不依赖 WinForms / Console，测试工程直接驱动整套管线。

## 许可协议

本项目采用 [PolyForm Noncommercial License 1.0.0](LICENSE.md) 授权：允许个人及非商业用途使用、修改和分发；**禁止商业用途**，商业使用需另行获得授权。
