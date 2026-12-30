# MovieShare

Windows 小工具：把本机电影变成一条 HTTP 直链，供浏览器、播放器或 VRChat 视频播放器直接拉流观看。

可以单独在本机使用（浏览器/播放器直接打开 `http://127.0.0.1:8765/片名.mp4`），也可以配合 **Radmin VPN** 这类虚拟局域网软件，把链接发给异地朋友，让多个人同时从你的电脑拉流看同一部电影。当前版本的自定义 IP 白名单只放行 `127.0.0.1` 和 `26.x` 网段（Radmin VPN 的默认网段）；其他内网组网软件见下文「替换虚拟局域网软件」。

---

## 它能做什么

- **MP4 秒开直链**：只读取 `moov` 元数据并在内存中重写，选哪条音轨/字幕就过滤成哪条，不复制 5GB 文件，切换即时生效。
- **MKV 自动转 MP4**：识别全部音轨与字幕；视频为 H.264 且 8bit 时直接 `-c:v copy` 封装，HEVC / 10bit 自动重编码为 H.264 8bit；全部音轨统一转 AAC 立体声，字幕按类型处理（见下表）。
- **HTTP 服务**：单端口（默认 8765，占用自动换端口）、支持 Range/206 拖动、CORS、IP 白名单（127.0.0.1 与虚拟局域网 26.x 网段，其余返回 403）。
- **转换前预估**：弹窗显示片长、编码、分辨率、预计耗时，由你确认后才开始；转换中可随时取消，取消会结束 ffmpeg、删除临时文件并关闭服务。
- **界面**：无边框深色卡片式，音轨/字幕下拉框文案为「默认」「默认（英语…）」；底部开关控制服务启停，启动软件时不会自动开服务。

## 目录结构

```
src/MovieShare.cs     全部源码（C# WinForms，单文件）
app.ico               应用图标（编译时嵌入）
docs/                 开发记录
ffmpeg/bin/           本地放 FFmpeg 运行库（不入库，见下）
```

成品不放在仓库里：编译好的程序作为 [Releases](https://github.com/kommend2020/MovieShare/releases/latest) 附件发布，仓库只保留源码与文档。推荐下载 **`MovieShare-1.0-full.zip`**（已内置 FFmpeg，解压即用）；只处理 MP4 也可以只下 `MovieShare.exe`。

## 快速开始

1. 从 [Releases](https://github.com/kommend2020/MovieShare/releases/latest) 下载 `MovieShare-1.0-full.zip` 解压到任意目录，例如 `D:\Useful_Tool\MovieShare\`。压缩包内已含 `MovieShare.exe` 和 `ffmpeg\bin\` 全部运行库，开箱即用；只分享 MP4 也可以只下载 `MovieShare.exe`。
2. 如果单独下载 exe，需自备 FFmpeg 运行库：在同级目录建 `ffmpeg\bin\`，放入以下 9 个文件（原因见「关于 FFmpeg」）；只处理 MP4 可跳过：
   `ffmpeg.exe`、`ffprobe.exe`、`avcodec-63.dll`、`avdevice-63.dll`、`avfilter-12.dll`、`avformat-63.dll`、`avutil-61.dll`、`swresample-7.dll`、`swscale-10.dll`
3. 双击 `MovieShare.exe`。
4. 点「选择影片」选一个 `.mp4` 或 `.mkv`。
5. 选音轨、选字幕（只有一条时显示「默认」）。
6. 点底部开关启动服务，点「复制链接」。
7. 点「在浏览器里打开测试」确认自己能播。首次启动服务 Windows 可能弹出防火墙询问，勾选允许；也可以点界面里的「放行防火墙（管理员）」，在 UAC 弹窗点“是”。

## 两种使用方式

### 1. 单独使用（本机）

不依赖任何其他软件，直接把自己电脑上的电影变成浏览器/播放器可用的直链：

- 启动服务后窗口会显示「端口: 8765」。没连虚拟局域网时检测不到 26.x 地址，链接框提示「未检测到 Radmin IP（26.x）」、不会自动生成链接，「在浏览器里打开测试」按钮也不可用；但服务已经监听在本机所有网卡上，手动访问 `http://127.0.0.1:<端口>/片名.mp4` 即可播放（片名要做 URL 编码）。
- 适用场景：本机测试片源、确认音轨/字幕选择是否正确、用浏览器直接看而不开本地播放器、作为 Radmin 连上之前的自检。

### 2. 结合 Radmin VPN 等虚拟局域网（异地分享 / 一起看）

家里没有公网 IP、也不做端口映射时，用虚拟局域网软件把两边放进同一个虚拟网段，再把本机生成的链接发给朋友即可。

以 **Radmin VPN** 为例：

1. 双方都安装 Radmin VPN，并加入同一个网络（同一网络名和密码）。
2. 打开 MovieShare，软件会自动检测本机的 26.x 地址，界面显示「Radmin IP: 26.x.x.x」「访问范围: 本机 + 26.x」。
3. 选影片、选音轨与字幕，打开底部开关，点「复制链接」，得到形如 `http://26.x.x.x:8765/片名.mp4` 的链接。
4. 防火墙：首次启动服务 Windows 会弹窗询问，勾选专用网络允许；或点界面里的「放行防火墙（管理员）」按钮，在 UAC 弹窗点“是”。
5. 先自己点「在浏览器里打开测试」确认能播，再把链接发给朋友。
6. 朋友在自己的浏览器里打开该链接；能播，说明整条链路通了。

**在 VRChat 里一起看：**

- 朋友把链接粘贴到 VRChat 视频播放器的 URL 栏；你自己也用同一条链接进同一个世界。
- VRChat 客户端需在 `Settings → Comfort & Safety` 打开 `Allow Untrusted URLs`，否则报 `URL is not permitted`。
- 建议用 `Friends+` / `Invite+` 等私有实例；公开实例常被世界作者限制视频域名。
- VRChat 播放器**不显示任何软字幕**；想看到字幕，在 MovieShare 里选择带「烧录」后缀的字幕条目，让字幕压进画面。
- 每个观众各自独立拉流，没有组播：源片平均码率约 4.4 Mbps，按每人 6 Mbps 预留上传；5 人约 30 Mbps，看人数决定。
- 播放器对 7.1 环绕声兼容性差，转换流程已统一转成 AAC 立体声。

**替换虚拟局域网软件：**

当前版本的自定义 IP 白名单只放行 `127.0.0.1` 和 `26.x`，也就是只适配 Radmin VPN 的默认网段。想用 ZeroTier（常见 10.x / 172.x / 192.168.x）、Tailscale（100.64.x）或纯局域网分享，需要改两处源码后重新编译：

- `MiniHttpServer.Allowed()`：把对应网段加进放行条件（现在只判断 `StartsWith("26.")`）；
- `DetectRadminIp()`：改为识别你要用的网段，否则找不到 26.x 时会回退 `127.0.0.1`，界面不会自动生成对方可用的链接。

## MKV 转换规则

选 MKV 后点开关会先弹确认框，列出片长、编码、分辨率、预计耗时与输出大小（约源文件 0.55 倍），确认后开始转。

| 项目 | 处理方式 |
| --- | --- |
| 视频 H.264 / 8bit | 直接复制封装，快 |
| 视频 HEVC / 10bit 等 | 重编码为 H.264 + yuv420p（`libx264 veryfast crf20`，`-bf 0` 避免烧录时时间戳报错） |
| 音轨 | 全部保留，统一转 AAC 立体声 192k，写入语言与标题 |
| 文字字幕（SRT/ASS 等） | 不烧录时转 `mov_text` 软字幕；选中带「烧录」后缀的条目则压进画面 |
| 图形字幕（PGS/VobSub） | MP4 无法保存，只能烧录；不选烧录则跳过并在界面提示 |

输出写在源视频同目录：

- 不烧录：`<原名>.vrchat.mp4`
- 烧录第 N 条字幕：`<原名>.vrchat.sN.mp4`
- 已存在同名缓存会直接复用；转换中写 `.part.mp4`，成功后再改名，取消/失败自动删除。

预计耗时：重编码按 1080p 约 7 倍实时、按像素数反比缩放估算；实测过的机器会写 `convert_speed.txt` 做校准。复制封装模式很快（约 0.25 分钟/GB）。

## 关于 FFmpeg

`ffmpeg\bin\` 下的 9 个运行时文件约 235MB，超过 GitHub 单文件 100MB 上限，因此不提交到仓库；Release 的 `MovieShare-1.0-full.zip` 已内置。如果单独下载 exe，你可以：

- 从 [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) 或 [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds/releases) 下载 Windows 共享版（shared build），把 `bin\` 下上述 9 个文件复制到 `ffmpeg\bin\`；
- 或从本机已有 FFmpeg 安装目录（例如 Filee 的 `engines\ffmpeg\bin`）复制对应文件。

程序查找顺序：`exe 同级\ffmpeg\bin` → `exe 同级\ffmpeg` → `exe 同级` → 本机 Filee 目录 → 系统 PATH。只处理 MP4 且不需要转换时，没有 FFmpeg 也能跑，选 MKV 时会提示缺少 FFmpeg。

FFmpeg 遵循其自身许可（LGPL/GPL），本项目仅调用其可执行文件。

## 构建

无需 Visual Studio，用 .NET Framework 4.x 自带的 `csc.exe` 即可：

```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe ^
  /out:MovieShare.exe /win32icon:app.ico ^
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll ^
  /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
  src\MovieShare.cs
```

## 已知限制

- 仅支持 Windows，依赖 .NET Framework 4.x。
- 一次只分享一个文件；同一时间只跑一个服务端口。
- VRChat 不显示软字幕，也不识别 HEVC 10bit；这两点靠烧录和重编码绕过。
- 图形字幕（PGS）不能以软字幕形式存进 MP4。
- 直链是明文 HTTP，只适合在受信任的虚拟局域网里给朋友用，不要暴露到公网。
