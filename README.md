<p align="center"><img src="src/CallJot/Assets/CallJot.png" width="84" alt="声笺图标"></p>
<h1 align="center">声笺 · CallJot</h1>
<p align="center">在 Windows 上录制微信通话、整理逐字稿与回顾重点，按需安装播放器和 AI 插件。</p>
<p align="center"><a href="LICENSE">MIT</a> · <a href="https://github.com/BeiChen-CN/CallJot/releases">下载</a> · <a href="https://github.com/BeiChen-CN/CallJot/issues/new/choose">反馈问题</a></p>

需要 Windows 11 x64、桌面版微信、可用麦克风及系统媒体组件。声笺是独立的第三方工具，与微信或腾讯无隶属关系。**请在录制前征得通话各方同意。**

![录音台主界面](docs/images/studio.png)

## 安装与升级

从 [Releases](https://github.com/BeiChen-CN/CallJot/releases) 下载主程序。以下说明适用于 **1.6.0** 及以上版本。

| 主程序 | 安装包 | 便携包 | 运行环境 |
| --- | --- | --- | --- |
| 标准版 | `CallJot-Setup-win-x64.exe` | `CallJot-win-x64.zip` | 自带 .NET 运行时 |
| 精简版 | `CallJot-Slim-Setup-win-x64.exe` | `CallJot-Slim-win-x64.zip` | 需安装 [.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0) |

- 退出旧版后运行安装包，或将便携版解压至新目录运行 `CallJot.exe`。安装向导支持自定义目录、桌面快捷方式与开机自启动；升级沿用原有选择，更换目录不会移动录音与设置。
- 静默安装参数：`/S /DESKTOP=0 /AUTOSTART=0 /D=D:\Apps\CallJot`（`1` 开启、`0` 关闭，`/D` 放最后）。
- 关闭窗口后可在托盘打开快捷面板，右键退出。「关于 → 检查更新」自动区分版本与安装方式，经用户确认后执行更新。

### 按需安装插件

在「插件」页下载安装，应用会校验 `release-index.json` 的 ECDSA 签名、SHA-256、接口版本与 x64 架构。离线安装请将插件 ZIP 与对应版本的 `release-index.json` 置于同一目录（仅 ZIP 时须与主程序目录 `plugins.sha256` 一致）。插件默认使用稳定通道，可在插件页切换至签名 `-preview` 测试通道。

> 应用内验证清单签名与 SHA-256，不代替 Windows Authenticode 证书；插件在本机进程内运行，请仅使用可信发布包。

| 插件 | 功能 |
| --- | --- |
| `CallJot.AudioPlayer.zip` | 波形定位、0.5×–2× 倍速、A/B 循环、书签、续播 |
| `CallJot.VideoPlayer.zip` | MP4 / WMV 回放、缩放、字幕、画中画、A/B 循环与书签 |
| `CallJot.AI.zip` | 本地 Whisper 与远程转写、实时字幕、流式摘要与模板 |
| `CallJot.StatusAdapter.zip` | 示例状态适配器，在诊断页显示匿名状态 |
| `CallJot.TextCleanup.zip` | 示例文本处理器，整理逐字稿空格并预览修订 |
| `CallJot.Notion.zip` | 预览后追加文字到已授权的 Notion 页面 |
| `CallJot.FeishuNotes.zip` | 预览后追加文字到已授权的飞书新版文档 |

## 录制与异常恢复

1. 在「设置」中选择与微信一致的麦克风、保存目录与录制格式。可点击「检测设备」进行最长 10 秒内存试录，或预览确认窗口与灵动岛（预览不会采集内容）。
2. 接通后弹出确认窗口，核对联系人、录制范围和分轨选项。**仅在手动确认后开始录制**；关闭、按 Esc 或选「本次不录」均不录制。
3. 视频仅捕获选定通话窗口，不会回退到整屏；请保持窗口可见。
4. 录制中可通过主窗口、灵动岛或托盘添加书签、暂停、继续与停止。音频支持 WAV、MP3、M4A、FLAC、Ogg Opus（48 kHz，使用 [Concentus](https://github.com/lostromb/concentus)），可选左右分轨（左通话 / 右麦克风）；视频支持 MP4 / WMV、15–30 fps、360p–1080p。
5. 默认文件名 `{日期}_{联系人}`（支持 `{年}`、`{月}`、`{日}`、`{时间}`、`{类型}`）。暂停期间不采集，视频每 2 分钟封装临时段，异常退出后可通过 `.calljot` 会话或「设置 → 检查录制」恢复已完成段。

![录制确认预览](docs/images/recording.png)

- 灵动岛与托盘按优先级提示磁盘不足、窗口最小化、画面停滞与音画输出偏差（可在录制设置选择 250 / 500 / 1000 ms 阈值）。
- 支持全局快捷键（默认关闭）、外观高对比度、英文界面预览以及紧凑 / 迷你录音台 / 无边框窗口模式。
- 开启「设置 → 完全离线模式」将阻止所有官方外部联网请求，仅允许本地转写、离线导入和本机回环 AI 服务。

## 录制库、逐字稿与回顾

![录制库与六色标筛选](docs/images/library.png)

- **录制库与筛选**：首次打开会将目录内媒体录入本机 SQLite（保留原文件与旧 JSON）。支持全文搜索、重命名、移动、重新关联、裁剪合并转码、历史 WAV 无损压缩及回收站。条目支持六种色标、标签、收藏和置顶，漏斗按钮支持组合筛选并与搜索词、状态叠加。
- **联系人与跨通话回顾**：按 `Ctrl+K` 检索已建档联系人并直达时间线。在「资料库管理」可按范围生成本机日报 / 周报、编辑记忆卡片、追踪承诺与关键数字归一化变化（含千分位、万元 / 亿元），或按项目与日历归集报告包。
- **逐字稿与导出**：支持编辑分句、说话人标注、批注收藏与不可变版本恢复，点击有时码句子联动回听（需新版播放器插件）。可导出 Markdown、Word、图片型 PDF、JSON、CSV、SRT、VTT，或经确认后归档到笔记库（兼容 Obsidian / Logseq）、同步本机[思源笔记](https://github.com/siyuan-note/siyuan/blob/master/docs/API.zh-CN.md)以及 Notion / 飞书文档。

![逐字稿与摘要视图](docs/images/transcript.png)

## AI 转写与隐私保护

- **本地模型与加速**：支持 Tiny、Base、Small、Medium、Large v3 Turbo、Large v3（含 Q5 量化），可从 [Hugging Face 官方源](https://huggingface.co/ggerganov/whisper.cpp/tree/main)、镜像或本地文件导入并校验 SHA-256。支持 CPU、Vulkan 与 CUDA 13 加速包（可配置 CUDA 显存预留）。Base / Small / Medium 等多语言模型支持灵动岛双语实时字幕。
- **远程与本机服务**：语音接口使用 OpenAI 兼容的 `/audio/transcriptions`（自动转 16 kHz PCM16 并按 <20 MiB 分片，不上传视频画面）；摘要接口使用 `/chat/completions`，支持 Ollama（默认 11434）与 [LM Studio](https://lmstudio.ai/docs/developer/rest/list)（默认 1234）本机模型发现。发送前均单独确认目标与内容范围，API Key 使用 Windows DPAPI 加密。
- **隐私模式与加密**：顶栏锁图标可一键进入隐私模式（可启用 Windows Hello，设置损坏仍保留验证）。「资料库管理」支持 AES-256-GCM 加密备份（`.cjvault`）和**本机加密库**（`.cjseal`，每通电话独立密钥，支持口令与恢复码双解密，验证密文后移除普通库原件与检索记录，密文存于 `%LOCALAPPDATA%\CallJot\Private`）。普通 ZIP 备份未加密，不含 API Key、本地模型、插件和本机加密库密文。

## 通话来源与验证范围

| 客户端或能力 | 当前验证范围 | 说明 |
| --- | --- | --- |
| 微信 4.2.1.52 | 已检查空闲窗口 | 真实通话尚待授权验证；纯音频宽限期内换窗且账号一致可延续原录制 |
| QQ NT 9.9.38.55173 | 合成控件验证 | 试验开关，默认关闭，仅识别单人通话 |
| 腾讯会议、飞书、钉钉 | 窗口与信号规则测试 | 未实测客户端版本，默认关闭 |
| Discord、Teams | 窗口、操作与计时规则测试 | 未实测客户端版本，仅尝试 `Discord.exe` / `ms-teams.exe`，默认关闭 |
| 本机 Whisper Base / Windows OCR | 合成样本验证 | 译文与 OCR 均需人工核对；OCR 仅处理手动选中的已保存截图 |

声笺通过只读 UI Automation 检测通话窗口。失效时请打开「通话识别诊断」导出脱敏报告，或将 [weixin.rules.json](src/CallJot/Detection/weixin.rules.json) 复制到 `%LOCALAPPDATA%\CallJot\weixin.rules.json` 调整。

### 主要数据位置

| 内容 | 位置 |
| --- | --- |
| 默认录制目录 | Windows「文档」下 `CallJot\Recordings` |
| 设置 / 资料库 / 回收站 | `%LOCALAPPDATA%\CallJot\` 下的 `settings.json`、`library.db`、`Trash` |
| 插件 / 本地模型 / 加密库 | `%LOCALAPPDATA%\CallJot\` 下的 `Plugins`、`Models`、`Private` |

首次运行会迁移旧 `WeChatCallRecorder` 目录数据且保留旧副本，建议提前备份。

## 开发、插件与发布签名

在 Windows 11 x64（.NET 10 SDK）中运行：

```powershell
dotnet build CallJot.sln -c Release
dotnet run --project tests/CallJot.Tests/CallJot.Tests.csproj -c Release --no-build -- --filter 'TestCategory!=InteractiveDesktop' --report-trx
dotnet run --project tests/CallJot.Tests/CallJot.Tests.csproj -c Release --no-build -- --filter 'TestCategory=InteractiveDesktop'
```

打包标准版、精简版与 7 个插件（输出至 `artifacts/`）：

```powershell
.\packaging\Build-Installer.ps1 -Both
.\packaging\Test-Packages.ps1
```

插件契约位于 `src/CallJot.Contracts`（x64、.NET 10、API 1），示例见 [状态适配器](plugins/StatusAdapter/StatusAdapterPlugin.cs) 与 [文本处理器](plugins/TextCleanup/TextCleanupPlugin.cs)。

推送与项目版本一致的 `v*` 标签会触发 GitHub Actions：完成构建、测试、安装包演练后，在受标签限制的 `release-signing` 环境中由 `packaging/Sign-Release.mjs` 生成签名清单 `release-index.json` 与 `SHA256SUMS`，并发布正式 GitHub Release（公钥随主程序嵌入，自行构建无需签名凭据）。

## 许可证与致谢

原创代码与资源采用 [MIT 许可证](LICENSE)。项目使用 [Windows App SDK](https://github.com/microsoft/WindowsAppSDK)、[NAudio](https://github.com/naudio/NAudio)、[Whisper.net](https://github.com/sandrohanea/whisper.net)、[whisper.cpp](https://github.com/ggml-org/whisper.cpp)、[Whisper](https://github.com/openai/whisper)（见 [Whisper.LICENSE](plugins/AI/Models/Whisper.LICENSE)）和 [Concentus](https://github.com/lostromb/concentus)。交互动效参考 [Motion Prompt](https://github.com/showheyohtaki/motion-prompt) 与[中文动效库](https://github.com/sadjjk/motion-prompt-zh)。
