<p align="center"><img src="src/CallJot/Assets/CallJot.png" width="84" alt="声笺图标"></p>
<h1 align="center">声笺 · CallJot</h1>
<p align="center">在 Windows 上录制微信通话，标记重点，按需安装播放器和 AI 转写。</p>
<p align="center"><a href="LICENSE">MIT</a> · <a href="https://github.com/BeiChen-CN/CallJot/releases">下载</a> · <a href="https://github.com/BeiChen-CN/CallJot/issues/new/choose">反馈问题</a></p>

需要 Windows 11 x64、桌面版微信、可用的麦克风和系统媒体组件。声笺是独立的第三方工具，与微信或腾讯没有隶属关系。**请在录制前征得通话各方同意。**

## 安装与升级

从 [Releases](https://github.com/BeiChen-CN/CallJot/releases) 下载主程序。以下说明适用于 1.4.0 及以上版本。

| 主程序 | 安装包 | 便携包 | 运行环境 |
| --- | --- | --- | --- |
| 标准版 | `CallJot-Setup-win-x64.exe` | `CallJot-win-x64.zip` | 自带 .NET 运行时 |
| 精简版 | `CallJot-Slim-Setup-win-x64.exe` | `CallJot-Slim-win-x64.zip` | 需安装 [.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0) |

两版均可独立录制音频和视频。退出旧版后运行安装包，或将便携版解压到新目录，再运行 `CallJot.exe`。安装向导支持选择安装位置。首次安装默认勾选「创建桌面快捷方式（CallJot）」和「开机自启动至托盘」，可分别取消。升级沿用之前的选择，自启动也可在应用设置中调整。更换安装位置不会移动录音和设置，旧程序目录仍保留。

关闭窗口后从托盘打开快捷面板，右键退出。可在「关于」中手动检查更新。静默安装可使用 `/S /DESKTOP=0 /AUTOSTART=0 /D=D:\Apps\CallJot`，其中 `1` 表示开启，`0` 表示关闭，`/D` 放在最后。

### 按需安装插件

在「插件」页点击 **下载安装**，应用会校验 GitHub 发布清单的 ECDSA 签名，再按插件接口、所需能力、最低主程序版本和 x64 架构选择插件。支持取消、禁用和一键更新。兼容插件可跨主程序版本复用。旧版未声明接口版本的插件只提示一键补装，不会直接加载。

离线安装时可把插件 ZIP 和对应发布的 `release-index.json` 放在同一目录，点击「离线安装」。仅提供 ZIP 时必须与可信主程序目录中 `plugins.sha256` 的摘要一致，跨构建复用请同时提供签名清单。插件在本机进程中运行，请仅使用可信发布包。

「关于 → 检查更新」自动区分标准版、精简版及安装与便携方式。用户分别确认下载与安装；录制、保存或资料库操作期间延后安装。更新使用 Windows PowerShell，重启后检查目标版本。应用内验证清单签名与文件 SHA-256，不代替 Windows Authenticode 证书。

| 插件 | 功能 |
| --- | --- |
| `CallJot.AudioPlayer.zip` | 波形定位、0.5× 至 2× 倍速、A/B 循环、书签、续播 |
| `CallJot.VideoPlayer.zip` | MP4 和 WMV 回放、画面缩放、精确定位、A/B 循环、倍速与书签 |
| `CallJot.AI.zip` | 本地语音识别、远程音频转写、流式摘要和自定义模板 |

## 录制与回听

- 「设置 → 完全离线模式」可停止应用更新、在线安装、模型下载和远程 AI 请求。切换时会取消进行中的官方联网请求，已发送内容无法撤回。请使用本地录制目录；本地 ZIP、模型文件导入和离线转写仍可用。
- 「设置 → 检测设备」可检查输入、系统权限、编码器和目录。手动点击「开始试录」才会播放测试音并采集麦克风，最长 10 秒。试录仅在内存中，可试听、删除或关窗清除。
- 确认窗口展示录制范围、麦克风、保存位置和分轨配置。窗口归属或接通依据失效后，原确认失效，恢复后需手动发起。空间不足时会提示，接近安全余量时停止保存。诊断页提供音频帧缺口、重复画面和进程负载趋势，静音期间的帧缺口不一定是丢帧。

1. 在「设置」中选择与微信一致的麦克风、保存目录和录制参数。可预览确认窗口和灵动岛，预览不会采集内容。
2. 微信接通后确认联系人与录制方式。默认仅录音，检测到视频通话时会提示选择。仅在确认后开始录制。关闭、按 Esc 或选择「本次不录」都不会录制。
3. 录制视频时只捕获选定的微信通话窗口。请保持窗口可见，最小化可能导致画面停留。窗口关闭或微信更新界面后可能需要重新确认。不会自动退回到捕获整个桌面。
4. 点击灵动岛或托盘面板添加书签、停止保存。打开「录制库」搜索、筛选、排序或切换卡片视图。播放器快捷键为空格、左右方向键和 Esc。

音频可选 WAV、MP3、M4A，44.1 或 48 kHz，压缩音频可选 96、128 或 192 kbps。勾选左右分轨时，微信声音在左声道，麦克风在右声道，默认混音。微信进程树内的其他声音和麦克风拾取的环境音也可能被录入，建议佩戴耳机。视频可选 MP4 或 WMV、15/24/30 fps、360p 至 1080p。实际性能取决于设备和系统编码器。压缩录音和录屏会临时写入 PCM 音轨，请预留磁盘空间。

默认文件名为 `{日期}_{联系人}`，例如 `20261215_小林.wav`。支持 `{年}`、`{月}`、`{日}`、`{时间}`、`{类型}`。联系人无法确定时可手填，留空使用「未知联系人」，同名文件自动编号。文件名可能包含个人信息，请谨慎分享。

![录制确认预览](docs/images/recording.png)

### 暂停和异常恢复

灵动岛和托盘优先显示磁盘空间、录屏窗口最小化、音画输出偏差、画面与音频异常。长时间安静只做提示，不会自动挂断或切换设备。录制设置中的音画偏差阈值可选 250、500 或 1000 毫秒，持续 3 秒以上才提醒。诊断报告提供峰值和相对录制时间。

- 主窗口、灵动岛和托盘可暂停、继续与停止。暂停会关闭当前采集源，恢复需再次确认窗口仍属于原通话。计时和书签不包含暂停时间。视频每两分钟封装一个临时段，正常结束后合并并验证音视频流，保存过程可能需要一段时间和额外空间。
- 程序异常退出后，在原录制目录内查找 `.calljot` 会话。启动提醒或「设置 → 检查录制」可预览、另存副本或暂留。已完成段及可读 PCM 优先保留。损坏的视频段可能跳过，中断前尚未写盘的内容无法恢复。请在核对恢复结果前保留原件。
- 「设置 → 配置快捷键」可启用全局快捷键，默认关闭。支持改键与单项禁用。开始键仍要求确认；多路通话时先在快捷面板选择目标。

## 本地资料库

首次打开录制库会将当前目录的媒体及可匹配的旧版播放记录录入本机 SQLite。旧文件和 JSON 仍保留。每次通话有独立编号，同一通话重试产生的多份文件各有媒体编号。旧文件没有可靠分轨信息时不会猜测声道来源。

- 在文件右侧的「更多文件操作」中重命名、移动、重新指定缺失文件或移至回收站。移动后的录制仍会显示在资料库中。系统外部移动的文件请重新关联，同名冲突时不会覆盖现有文件。
- 「资料库管理」提供回收站、备份、恢复和迁移诊断。恢复会校验清单和媒体，在所选位置新建目录并合并记录。再次恢复已有项目会产生独立副本。只恢复可信来源的备份。
- 备份含媒体、回收站内容、已入库的转写与摘要、播放进度、书签及可移植设置。缺失媒体仅保存索引。**备份 ZIP 未加密**，不含 API Key、麦克风标识、显示器标识、背景图片、本地模型和插件。新设备需重新授权。
- 「迁移诊断与回退」可查看未匹配的旧记录，或切换至文件夹模式，退出托盘并重启后生效。文件夹模式只读取当前目录及旧版历史，保留数据库与回收站。切换前请备份。

## AI 与隐私

- **本地转写**支持 Tiny、Base、Small、Medium、Large v3 Turbo、Large v3 六种多语言 Whisper 模型及各自的 Q5 量化版。在「AI 转写 → 下载模型 / 管理模型」选择 [Hugging Face 官方源](https://huggingface.co/ggerganov/whisper.cpp/tree/main)、第三方镜像或本地文件。下载或导入后会校验文件大小与 SHA-256，切换不会删除其他模型。旧版 Base 模型仍可使用。轻量设备可先尝试 Tiny Q5，较大的模型对内存和处理速度要求更高。
- **远程语音转写**使用 OpenAI 兼容的 `/audio/transcriptions`。确认后提取音轨，转换为 16 kHz 单声道 PCM16 WAV，按低能量位置分片，每次请求小于 20 MiB。服务商可能有更低的限制。不会上传视频画面。仅返回纯文本时，时间代表分片范围，显示“约”。
- **双轨逐字稿**仅对有分轨标记的录制分别识别左右声道，按同一时间轴排列。左侧为通话进程，右侧为麦克风，可能受回声和环境声影响。旧立体声文件按普通录音处理。
- **任务中心**支持批量选择、查看进度和重试。使用资料库时，已完成的远程分片可在原文件、服务、模型与提示词不变时复用。重新发送前仍需确认。重跑会新增历史版本。备份包括转写版本，不含进行中的任务。
- **自动本地转写**默认关闭。在「AI 设置 → 语音转写」开启后，使用资料库时仅处理新录制并校验成功的文件，不自动上传或生成摘要。模型缺失时请先安装本地模型，再在任务中心重试。
- **AI 摘要**使用 `/chat/completions`，可与本地 Whisper 或语音接口搭配。先保留转写，再单独确认是否向摘要服务发送文字、模板和补充要求。有时码时可关联重点标记。支持流式响应、普通 JSON 和五套可编辑模板。
- **本机服务**可从「AI 设置 → AI 摘要」选择 Ollama（默认 11434）或 LM Studio（默认 1234），修改端口后点「刷新本机模型」，也可直接填模型名。「测试连接」仅使用固定短句或短静音，可能消耗服务额度。完全离线模式只允许访问本机回环服务，请自行确认所选服务也在本地处理数据。
- **全局热词**每行一个，支持 UTF-8 TXT 导入、去重和导出。热词会传给语音识别服务，发送前会列出内容。启用摘要时，工作区的补充要求只用于摘要。热词保存在本机设置中，资料库备份不含热词和 API Key。

语音和摘要分别配置服务地址、模型名及 API Key。旧配置仅用于原来选中的服务。发送前会显示目标和内容范围，可选择仅本地转写。请核实服务商条款并取得授权。API Key 使用当前 Windows 账户的 DPAPI 加密，录制文件和导出文本未加密。背景图仅引用本机路径，移走图片后可重新选择。

## 数据和识别规则

| 内容 | 位置 |
| --- | --- |
| 默认录制目录 | Windows「文档」下的 `CallJot\Recordings` |
| 用户设置 | `%LOCALAPPDATA%\CallJot\settings.json` |
| 本地资料库 | `%LOCALAPPDATA%\CallJot\library.db`，含播放进度、书签、转写与摘要 |
| 旧版播放记录 | `%LOCALAPPDATA%\CallJot\Playback` |
| 回收站 | `%LOCALAPPDATA%\CallJot\Trash`，恢复自备份的项目保存在恢复目录的 `Trash` 中 |
| 可选插件 | `%LOCALAPPDATA%\CallJot\Plugins` 下按 API 版本隔离 |
| 本地语音模型 | `%LOCALAPPDATA%\CallJot\Models`，选择记录为 `%LOCALAPPDATA%\CallJot\whisper-model.txt` |

「关于」页展示版本、运行环境和已安装插件。复制环境信息只包含应用版本、系统与 .NET 版本、架构和插件名称，不含文件路径、联系人、API Key 或录制内容。

首次运行会迁移旧 `WeChatCallRecorder` 目录的设置、默认录制目录、模型和播放记录。旧配置保留，已有新目录不覆盖。建议先退出旧版，做好备份。自定义保存位置不变，若新旧目录同时有录音，可在设置中切换。

声笺通过只读 UI Automation 检查微信通话窗口、计时控件和视频标志。识别失效时请恢复通话窗口并打开「通话识别诊断」。可将[规则文件](src/CallJot/Detection/weixin.rules.json)复制到 `%LOCALAPPDATA%\CallJot\weixin.rules.json`，按版本调整后重启。无效规则会回退到随附规则，诊断页显示当前来源。

开发版可在「设置 → 通话与隐私 → 管理来源」分别开关微信和 QQ NT。**QQ NT 处于试验阶段，默认关闭，尚未通过真实通话验收。** 仅尝试识别单人通话。通话计时和挂断按钮就绪后才询问，有明确视频操作时才提供录屏选项。两路通话分别确认、保存，换窗后需重新确认。诊断页可检查窗口是否匹配、缺少哪些控件。

「静默忽略」只跳过提醒，不会自动录制。来源、微信原始 ID（`wxid_` 开头）或 QQ 号码以及昵称必须同时匹配。客户端未提供账号、昵称变化或规则冲突时仍会询问。手动添加的规则仅保存在本机设置中，不随资料库备份迁移。关闭 QQ NT 即可恢复默认的微信单来源监听。

提交问题请使用 [Issue 模板](https://github.com/BeiChen-CN/CallJot/issues/new/choose)。请勿附带真实录音、身份信息、密钥或完整配置。窗口结构和状态列表包含本机进程信息，分享前请使用「导出脱敏报告」并检查内容。

## 开发与发布

安装 .NET 10 SDK，在 Windows 11 x64 的 PowerShell 中运行以下命令。只构建源码不会下载模型。

```powershell
dotnet build CallJot.sln -c Release
dotnet run --project tests/CallJot.Tests/CallJot.Tests.csproj -c Release --no-build -- --filter 'TestCategory!=InteractiveDesktop' --report-trx
dotnet run --project tests/CallJot.Tests/CallJot.Tests.csproj -c Release --no-build -- --filter 'TestCategory=InteractiveDesktop'
```

桌面测试只录制其自建窗口和合成音轨，需要交互式桌面。普通构建输出没有插件校验清单，需要体验插件时请运行打包后的主程序。

```powershell
.\packaging\Build-Installer.ps1 -SharedRuntime
.\packaging\Build-Installer.ps1
.\packaging\Test-Packages.ps1
```

打包脚本下载并校验 NSIS，支持 `-Compiler` 指定已有 `makensis.exe`。输出位于 `artifacts/`。GitHub Actions 在主分支提交和拉取请求中构建、执行非桌面测试并验证安装包和插件。推送与项目版本一致的 `v*` 标签时生成 GitHub Release，并附加 `SHA256SUMS`。

### 发布签名

插件接口定义于 `src/CallJot.Contracts`。仅破坏兼容的改动才提升 `PluginApi.Version` 和契约程序集主版本。运行时加载前核对清单，并验证文件是否与签名中的摘要一致。

正式版使用限制 `v*` 标签的 GitHub 环境 `release-signing`，私钥保存在环境 Secret，公钥嵌入主程序。轮换时先发同时信任新旧公钥的过渡版，再切换签名脚本和环境密钥，确认已升级后移除过期公钥。私钥泄露时应立即撤销，暂停自动更新并通过独立可信渠道重新分发公钥。自行构建不需要正式版签名凭据。

## 许可证与致谢

原创代码与资源采用 [MIT 许可证](LICENSE)。第三方组件、模型和动效遵循各自的许可证与署名。项目使用 [Windows App SDK](https://github.com/microsoft/WindowsAppSDK)、[NAudio](https://github.com/naudio/NAudio)、[Whisper.net](https://github.com/sandrohanea/whisper.net)、[whisper.cpp](https://github.com/ggml-org/whisper.cpp) 和 [Whisper](https://github.com/openai/whisper)。模型许可见 [Whisper.LICENSE](plugins/AI/Models/Whisper.LICENSE)。交互动效参考 [Motion Prompt](https://github.com/showheyohtaki/motion-prompt) 和[中文动效库](https://github.com/sadjjk/motion-prompt-zh)。
