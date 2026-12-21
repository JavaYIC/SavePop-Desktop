# SavePop

SavePop 是用 C#、.NET 10 和 WPF 编写的独立 Windows 视频下载器。[桌面端](src/SavePop.App/)和 [Edge 扩展](extension/) 在同一仓库维护，共用版本号，分别打包。[本机桥接](src/SavePop.Host/) 随桌面端一起提供。

[下载 Windows 安装包](https://github.com/JavaYIC/SavePop-Desktop/releases/latest) · [单独下载 Edge 扩展 ZIP](https://github.com/JavaYIC/SavePop-Desktop/releases/latest/download/SavePop-edge-extension.zip) · [下载 1.0.1 桌面便携 ZIP](https://github.com/JavaYIC/SavePop-Desktop/releases/download/v1.0.1/SavePop-portable-windows-x64.zip)

## 使用

1. 首次使用请先安装 Windows 桌面端。安装包已包含扩展，无需再下载扩展 ZIP。
2. 在 Edge 打开 `edge://extensions`，开启「开发人员模式」，点「加载解压缩的扩展」。选择安装目录下的 `extension` 文件夹。单独下载扩展时，先解压再选择包含 `manifest.json` 的文件夹。
3. 将鼠标移入视频画面，点击右上角的「下载」。移出播放器后按钮会隐藏。YouTube 和 B 站详情页无需先播放视频。桥接程序会按需启动 SavePop。默认保存到 Windows「下载」目录下的 `SavePop` 文件夹，可在设置中更改。

如需屏蔽某个网站的悬浮按钮，点 Edge 工具栏的 SavePop 图标，开启「隐藏本站悬浮按钮」。设置只保存在当前浏览器配置中，对地址栏中同一主机名的所有页面和内嵌播放器生效。其他子域名、扩展菜单里的手动下载和桌面端不受影响。关闭同一开关即可恢复。

桌面端也可以粘贴网址，按 Enter 添加。Ctrl+L 聚焦网址，Ctrl+F 在当前分类按标题或来源查找，Esc 清空搜索。任务按完成时间或创建时间倒序排列。设置里可以选择最高可用画质、最高 1080p 或最高 720p，以及 1 至 3 项同时下载。已入队任务保留原始目录与画质设置。降低并发数不会中断已开始的任务。

SavePop 优先选择可用的最高分辨率和帧率的 MP4，画面和音频分开时用 FFmpeg 合并。支持 YouTube 和 B 站详情页链接，以及可解析的网页媒体地址。YouTube 在同分辨率、同帧率下优先选择 HTTPS 直连，再比较码率。

完整 MP4 直链由 C# 直接下载。服务器支持可靠的字节范围请求时，最多并行下载 8 个分段。取消或中断后，可重试的直链会复核服务器版本和已保存分段的 SHA-256，复用通过验证的部分。服务器不支持时改为单连接。B 站视频详情页通过 yt-dlp 选出原始音视频流，由 C# 并行下载，最后用 FFmpeg 无损封装成 MP4。无法走分轨下载时自动使用原流程。

只要画面时，在桌面端粘贴 B 站 BV 或 av 视频详情页链接，点「仅视频」。也可在该视频页打开 Edge 的 SavePop 扩展菜单，点「仅视频 · 无声 MP4」。程序保留指定分 P，按当前画质上限选择最高可用的独立 MP4 视频轨，直接封装，不转码。文件名以「（仅视频）.mp4」结尾。没有可用独立视频轨时会提示失败。网页悬浮按钮、「添加下载」和回车仍按原流程下载有声视频。

YouTube 的 HLS 下载最多并行请求 4 个分片。遇到临时网络故障时会延迟重试，必要时重新解析一次同画质的媒体地址并降低并发。HLS 出错后会优先尝试同画质的 MP4 直连，其次尝试可直接封装为 MP4 的 VP9 或 AV1 视频流，不降低帧率。缺失分片不会作为成功任务保存。进度按视频和音频分轨计算，总量不可靠时仅显示传输状态，文件校验并保存后才显示完成。

默认匿名下载。YouTube 要求验证时，点「登录重试」可打开原视频并勾选需要重试的任务。默认只勾选当前一项。网络恢复后可用「普通重试」一次重试所选任务，保留各自的画质、音频格式和保存位置。网页能播放不代表桌面端已登录。

仍需登录时，可在同一窗口点「选择登录文件并重试」，手动选择自己的 Netscape 格式 cookies.txt。此文件可用于访问账号，请勿分享。SavePop 不会自动读取浏览器，只读取一次所选文件中的有效 YouTube 条目。每个勾选的任务使用独立临时副本，结束后清理。文件路径和登录内容不写入任务记录，普通重试和新任务不会继承之前的登录信息。登录不能替代网站要求的验证或访问权限。

## 抖音公开视频

粘贴抖音作品详情页（如 https://www.douyin.com/video/7675978395465306057 ），按回车即可下载。支持公开单条视频和从该视频提取音频。SavePop 按作品编号读取公开播放源，优先保存原生清晰度的 MP4，校验实际分辨率与时长。竖屏视频按短边计算画质，例如 720×1280 对应 720p。

直接保存播放版，不使用平台加水印的分享版，不裁剪、不转码。作者已经放进画面的文字或标识会保留。仅支持无需登录即可访问的作品，暂不含图集、直播或手机分享短链。

## 知乎想法、回答和文章

在 Edge 浏览知乎文章或回答时，悬停在带独立视频编号的卡片上，点「下载」即可保存这一段，无需先播放。扩展把该段的独立视频地址交给桌面端，网页当前的播放清晰度不影响下载。想要最高档，请将桌面端画质设为「最高可用画质」。无法唯一识别的卡片不会自动下载第一段，可用下方的「选择下载」。

粘贴公开的想法（/pin/）、具体回答（/question/…/answer/…）或专栏文章（zhuanlan.zhihu.com/p/…）链接，回车下载正文中的第一段视频。需要其他段落时，在桌面端点「选择下载」或按 Ctrl+Enter，按原文顺序勾选。悬停在选项上可查看标题和分辨率。

程序从知乎播放清单选择符合画质上限的 MP4，竖屏按短边计算。文件直接保存，不转码。只识别公开正文里的知乎原生视频，普通文字链接、推荐内容、需登录或付费的内容不在此范围。原有独立视频页（/zvideo/）保持原来的下载方式。

## 快手公开短视频

粘贴快手作品的完整详情页链接（如 https://www.kuaishou.com/short-video/3x5pf8ia4zc76tc ），按回车下载。程序按作品编号匹配公开播放清单，优先选择分辨率最高的 MP4，同分辨率依次比较帧率和码率。竖屏画质上限按短边计算。最高档可能是 HEVC 编码。

直接保存播放流，校验文件大小、画面尺寸、时长及清单中声明的音轨。程序不使用另加平台水印的分享导出，也不会擦除原片自带的字幕、台标或作者标识。暂不处理手机短链、图集、直播及私密作品。

## Reddit 视频与 GIF

在桌面端粘贴公开的 Reddit 单帖链接，按 Enter 或点「添加下载」。原生视频按画质设置选择 MP4，帖子提供独立音轨时自动合并。原生 GIF 和 i.redd.it 的 GIF 直链会保留动图格式。无需点「选择下载」。需要登录才能查看的内容不在此范围内。

## 选择下载

Instagram、Twitter/X、TikTok 和 Pinterest 的帖子可用内置的「选择下载」。无需安装或开启插件。普通「添加下载」、地址框回车和原悬浮按钮仍按原来的 MP4 流程工作。

1. 桌面端粘贴单条帖子地址，点「选择下载」或按 Ctrl+Enter。也可以在 Edge 打开帖子，点工具栏的 SavePop 图标，再点「选择下载」。更新解压缩扩展后需在 Edge 重新加载一次并刷新帖子。
2. 按预览、序号和媒体类型勾选。Ctrl+A 全选，点类型只选图片、GIF 或视频，Esc 取消。链接中明确的 Instagram 图片序号或 X 媒体序号会预先勾选，仍需确认。
3. 点「下载所选」或按 Ctrl+Enter。每项独立进入下载队列，可分别取消、重试和定位文件。按下载设置限制并发数，保持已有文件不被覆盖。原生 GIF 直接保存，X 用 MP4 提供的动图会转换为 GIF。

每次处理一条帖子，最多列出 100 项。公开媒体的可用性取决于网站、地区与帖子状态。相册、图文故事等仅列出实际能获取的媒体，不会把账号头像或推荐内容作为整页相册抓取。Edge 在主动点「选择下载」时可补充当前帖子已加载的媒体地址，不读取浏览器登录文件。请核对预览再确认。

下载记录保留帖子地址、序号和媒体标识，不保存从帖子解析出的临时直链。重试会重新核对媒体，内容已变化、仅浏览器可见或临时地址过期时，可能需要从原帖重新选择。

## 下载插件

### 音频提取

「音频提取」是默认开启的手动操作，开关在侧栏「插件」。网页悬浮按钮、桌面「添加下载」和地址框回车仍按原有画质设置下载 MP4。

- **已下载的视频** 在「已完成」找到视频，点「提取音频」选择格式。直接读取本机 MP4，原视频会保留，文件移走后不会自动联网。
- **新链接** 在桌面粘贴链接，点「提取音频」。也可以在视频页打开 Edge 工具栏里的 SavePop 弹窗，直接点一种音频格式。更换解压缩扩展文件后要在 Edge 重新加载该扩展。
- **TikTok 配乐** 在桌面粘贴公开帖子链接，点「提取音频」→「下载 TikTok 配乐」，也可以在 TikTok 帖子页打开新版 Edge 扩展弹窗，点「下载 TikTok 配乐」。保存帖子关联的独立音源，完整解码并核对时长，保留原文件编码。平台提供的版本可能比视频长，也可能只是正式发行歌曲的片段。无独立音源或校验失败时会提示原因，不会改用视频音轨。要保留视频实际播放的声音，仍选下方三个格式之一。
- **从 Edge 下载 TikTok 配乐** 点击时优先读取当前帖子已加载的独立音源，桌面端直接取音频，临时地址不写入下载记录。若页面没有匹配的配乐信息，桌面端会根据帖子网址解析。遇到帖子数据缺失或链接过期时，请刷新原帖，等内容加载后从扩展重新提交。
- **文件位置** 沿用下载目录和归档规则，重名时自动加序号。音频会成为独立任务，可以取消、重试、搜索和定位文件。不同格式可以与原视频同时入队。

| 选择 | 输出 |
| --- | --- |
| MP3 | 通用播放器适用。已是 MP3 时直接复制，其他编码使用高品质可变码率。 |
| M4A | AAC 或 ALAC 音轨直接封装，其他编码转换为 AAC。 |
| 原始音轨 | 保持音频编码，不转码。AAC 通常生成 `.m4a`，Opus 生成 `.opus`，其他编码按兼容容器保存。 |

网页链接优先获取独立音频流，只有音视频合并的来源才需要下载含画面的视频。已完成的视频提取第一条音轨。遇到静音视频、无法无损封装的音轨或缺少工具时会显示具体原因。音频操作需要 FFmpeg 和 FFprobe。

### 归档与自定义规则

打开侧栏的「插件」，启用「按网站归档」，新下载的视频就会分别保存在下载目录下的 `B站`、`YouTube`、`知乎` 等子文件夹。其他网站使用来源域名。默认关闭，旧记录和已有文件不会移动。

点「导出示例」可以得到 [B站学习视频插件](plugins/bilibili-study.savepop.json)。导入后先核对规则，再打开对应开关。版本 1 插件管理归档或画质，版本 2 插件声明可选的音频格式和保存子目录，例如 [听力收藏](plugins/listening.savepop.json)。详见 [自定义插件](plugins/README.md)。

## 本机开发

- 解决方案为 `SavePop.slnx`。桌面端、下载队列、消息桥接分别位于 `src` 下。
- 安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，或将 SDK 解压到 `.local/dotnet`。
- 在 PowerShell 运行 `./scripts/build.ps1`，把 [yt-dlp](https://github.com/yt-dlp/yt-dlp/releases) 的 `yt-dlp.exe` 和 [FFmpeg](https://ffmpeg.org/download.html#build-windows) 的 `ffmpeg.exe`、`ffprobe.exe` 放在 `.local/app/tools`。也可以通过 PATH 提供这些工具。
- 运行 `./scripts/register-edge.ps1`，在当前 Windows 账号下注册本机桥接。桌面程序为 `.local/app/SavePop.exe`。

测试时可用 `SAVEPOP_DATA_DIR`、`SAVEPOP_DOWNLOADS_DIR`、`SAVEPOP_TOOLS_DIR` 指定独立目录。已有 SavePop 窗口时先关闭，再启动测试实例。

## 数据和回归检查

下载记录与设置保存在 `%LOCALAPPDATA%\SavePop`。启动时优先读取 `downloads.json`，有损坏时尽量恢复有效记录，并尝试用 `downloads.json.bak` 补全。恢复后的首次保存会另存损坏的原件。带临时查询参数的直链不会将完整查询串写入重试记录，重启后可能需要重新从网页发起。下载目录中的 `.savepop-work` 保存可续传的临时数据。

Windows 上准备 .NET 10 SDK、Node.js、FFmpeg 和 FFprobe 后，运行 `./scripts/verify.ps1`。使用带 libmp3lame 和 libopus 的 FFmpeg，将 FFprobe 放在同目录或 PATH 中。脚本会检查格式、严格构建、管道、队列、媒体、WPF 界面与扩展，使用临时数据和回环服务器。WPF 检查在 `.local/qa/desktop` 下生成不同窗口尺寸的预览。可通过 `-Node` 和 `-Ffmpeg` 显式指定工具路径。

运行 `node tests/browser-smoke.mjs --hover-only` 可在临时 Edge 配置里检查按钮的显示、隐藏、位置和动效。它会启动本地测试页，不会提交下载任务。

不加 `--hover-only` 时，`tests/browser-smoke.mjs` 会实际向已注册的本机桥接发送一条下载任务。应先用独立数据目录和下载目录启动测试实例，并为脚本提供含有 video 元素和可下载媒体的回环测试页。

使用带声音的回环测试页时，可以追加 `--audio` 检查真实扩展弹窗。先让桌面端与测试脚本使用相同的 `SAVEPOP_DATA_DIR` 和 `SAVEPOP_DOWNLOADS_DIR` 测试路径，启用内置音频插件，然后运行 `node tests/browser-smoke.mjs http://127.0.0.1:8769/fixture.html --audio`。脚本将依次点击悬浮下载、MP3、M4A 和原始音轨，检查四次桥接回执。

## 发行版与更新

Windows x64 安装版 `SavePop-<版本>-windows-x64-setup.exe` 内置 .NET 桌面运行时、yt-dlp、FFmpeg 和 YouTube 所用的 Node.js。双击安装 EXE 即可安装到当前 Windows 账号。需要从浏览器下载时，在 Edge 扩展管理页加载安装目录下的 `extension` 文件夹。安装器在当前账号尚未注册 SavePop 桥接时会自动注册。已有桥接时沿用原来的路径。

正式版发布后可在 [GitHub Releases](https://github.com/JavaYIC/SavePop-Desktop/releases) 下载。使用桌面便携 ZIP 时，需要先安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。把该 ZIP 解压到自己可写的目录，在该目录运行 `SavePop.exe`。按本机开发一节把下载工具放到程序旁边的 `tools` 文件夹。

把 Edge 扩展 ZIP 解压到单独目录。用桌面 ZIP 中的脚本注册本机桥接，并用 Edge 加载该目录：

```powershell
.\register-edge.ps1 -ExtensionDirectory 'C:\Path\To\SavePop-Edge'
```

桌面端默认在启动时和之后每小时检查本仓库的最新稳定版。也可在「设置」中手动检查或关闭自动检查。检测到更高版本且提供可校验的 Windows 更新包时，搜索框右侧会出现「升级并重启」。下载队列空闲后即可点击。替换程序前会校验 SHA-256，升级后的窗口启动失败时会尝试恢复原程序。Edge 扩展通过单独的 ZIP 更新。

### 从旧版迁移

从本仓库下载的 Windows x64 版 1.0 可以直接升级至 [1.0.1](https://github.com/JavaYIC/SavePop-Desktop/releases/tag/v1.0.1)。等下载队列空闲，进入「设置」点「检查更新」，发现 1.0.1 后点「升级并重启」。之前碰到过校验失败的用户也请重新检查一次，以获取新的包信息。重启后在设置中确认当前版本。

本次应用内升级会保留原有记录、设置和视频文件，保留旧快捷方式和旧扩展需要的兼容入口。若电脑上已有两份内容不同的记录或设置，升级会停止以免覆盖。请先备份两份数据再处理冲突。Edge 扩展可单独更新。

1.0.1 的 `SavePop-windows-x64.zip` 专供 1.0 更新器使用。需要手动解压运行时，请下载 `SavePop-portable-windows-x64.zip`。如改用安装包迁移，首次启动会尝试迁移默认下载目录，并保留自定义下载位置。若新旧下载文件夹同时存在，程序会保留两边的文件，旧记录仍指向原路径。

从 [原仓库](https://github.com/JavaYIC/SavePop/releases/tag/v1.0.1) 安装的早期 1.0 在启动时自动检查更新。等下载完成，重新打开程序，点击「升级并重启」。升级到 1.0.1 后，桌面端会从 `JavaYIC/SavePop-Desktop` 检查后续版本。

## 本地打包

1.0.1 额外提供一次性兼容包，构建与验证见 [1.0 升级说明](compat/v1.0/README.md)。下列常规命令生成的是标准桌面包，不能直接替换 1.0.1 发布中的同名兼容包。

在仓库根目录用 PowerShell 运行以下命令。仅打包扩展时无需安装 .NET SDK。开发时也可以直接在 Edge 加载本仓库的 [extension](extension/) 目录。

| 需要的文件 | 命令 |
| --- | --- |
| `SavePop-edge-extension.zip` | `./scripts/package-release.ps1 -Target Extension` |
| `SavePop-windows-x64.zip` | `./scripts/package-release.ps1 -Target Desktop` |
| 两个独立的 ZIP | `./scripts/package-release.ps1` |

默认输出到 `.local/release/v<版本>/`。可以用 `-OutputDirectory` 指定其他目录。脚本不会覆盖已有的同名包。`VERSION` 与扩展版号同步，按 `1.0`、`1.0.1`、`1.0.2` 递增。打包不会升版或上传文件。发布标签为 `v<版本>`，只推送源码不会触发应用内更新。

维护安装版时，用 [NSIS](https://nsis.sourceforge.io/Download) 的 `makensis.exe` 运行 `./scripts/build-installer.ps1 -CompilerPath <路径>`。离线安装版要求 .NET 10 桌面运行时至少为 10.0.16，并使用 Node.js 24.24.0 的 Windows x64 独立可执行文件。准确的工具版本和下载来源见 [第三方组件说明](installer/notices/THIRD-PARTY.md)。可以用 `-RuntimeDirectory`、`-ToolsDirectory`、`-NodeExecutable` 和 `-FfmpegReleaseDirectory` 指定已有文件。构建脚本会校验工具的 SHA-256，并把第三方许可放入安装目录的 `licenses`。
