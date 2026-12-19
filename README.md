<p align="center">
  <img src="src/CallJot/Assets/CallJot.png" width="88" alt="声笺图标">
</p>

<h1 align="center">声笺 · CallJot</h1>

<p align="center">
  <strong>先确认，再录制。</strong><br>
  面向 Windows 11 的确认式多平台通话与会议录制、本地资料库及 AI 转写回顾工具。
</p>

<p align="center">
  <a href="https://github.com/BeiChen-CN/CallJot/releases/latest"><strong>下载 v1.8.0</strong></a> ·
  <a href="LICENSE">MIT 协议</a> ·
  <a href="https://github.com/BeiChen-CN/CallJot/issues/new/choose">反馈问题</a>
</p>

<p align="center">
  <code>Windows 11 x64</code> · <code>WinUI 3</code> · <code>.NET 10</code> · <code>本地优先</code> · <code>插件按需签名安装</code>
</p>

<p align="center">
  <a href="#快速开始">快速开始</a> ·
  <a href="#核心能力">核心能力</a> ·
  <a href="#插件中心">插件中心</a> ·
  <a href="#隐私与加密">隐私与加密</a> ·
  <a href="#兼容性与数据边界">兼容性</a> ·
  <a href="#开发与发布">开发与发布</a>
</p>

> 声笺是独立的第三方开源工具，与微信、QQ、腾讯会议、飞书、钉钉、Discord、Microsoft Teams 或其所属公司无隶属关系。运行需要 Windows 11 x64、可用麦克风及系统媒体组件。**默认仅启用微信监听，其余通讯/会议来源默认关闭（试验阶段）；请在录制前征得通话各方同意。**

<p align="center">
  <img src="docs/images/studio.png" width="90%" alt="声笺录音台主界面">
</p>

---

## 为什么选择声笺

从接通提醒、音视频留存到逐字稿与跨通话回顾，打造**轻量、可控、默认本地**的通话知识工作台：

| 原则 | 说明 |
| --- | --- |
| **确认式录制** | 仅在你手动确认后开始录音或窗口录屏，不静默采集，也不回退到整个桌面。 |
| **多平台可扩展** | 默认监听微信，可按需开启 QQ NT、腾讯会议、飞书、钉钉、Discord、Teams 试验性来源，各路独立确认与保存。 |
| **结构化录制库** | 六种色标、标签、收藏与置顶叠加筛选，支持全文检索、本机向量语义回顾、裁剪合并与无损压缩。 |
| **按需插件化** | 主程序保持精简，音视频播放器、AI 转写（Whisper / SenseVoice / FunASR）与云文档写入均通过签名清单按需安装。 |
| **默认本地隐私** | 支持完全离线模式、Windows Hello 界面锁与独立密钥本机加密库，外部请求均先确认。 |

---

## 快速开始

前往 [Releases](https://github.com/BeiChen-CN/CallJot/releases/latest) 下载主程序（以下说明适用于 **1.8.0** 及以上版本）：

| 版本 | 安装包 | 便携包 | 适用场景 |
| --- | --- | --- | --- |
| **标准版** | `CallJot-Setup-win-x64.exe` | `CallJot-win-x64.zip` | 自带 .NET 运行时，开箱即用 |
| **精简版** | `CallJot-Slim-Setup-win-x64.exe` | `CallJot-Slim-win-x64.zip` | 体积更小，需先安装 [.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0) |

1. **安装或解压**：退出旧版并做好备份后运行安装包，或将便携包解压至新目录运行 `CallJot.exe`。升级沿用原有选项，更换安装位置不会移动录音与设置（v1.7.0+ 资料库格式为 v4，旧版 `v1.6.0` 无法直接读取）。
2. **完成首次引导**：选定麦克风、保存目录和录制格式；可在「设置 → 管理来源」按需启停通讯/会议客户端，运行最长 10 秒内存试录或预览确认窗口与灵动岛（预览不会采集任何内容）。
3. **按需扩展功能**：在「插件」页安装播放器、AI 转写或笔记同步插件；关闭主窗口后自动驻留托盘，右键退出，在「关于 → 检查更新」手动检测更新。

<details>
<summary>静默安装参数</summary>

支持通过命令行控制安装行为（`1` 开启、`0` 关闭，`/D` 须放在最后）：

```powershell
CallJot-Setup-win-x64.exe /S /DESKTOP=0 /AUTOSTART=0 /D=D:\Apps\CallJot
```

</details>

---

## 核心能力

### 1. 确认式多平台录制与异常恢复

<table>
  <tr>
    <td width="52%" valign="top">
      <ul>
        <li><strong>独立来源与静默忽略</strong>：各通讯/会议来源独立会话键、进程树与确认窗口；支持按账号+昵称静默忽略提醒（绝不自动录制）。</li>
        <li><strong>接通确认</strong>：检测到通话后弹窗核对联系人、录制范围与分轨方式。关闭、按 Esc 或选「本次不录」均不会录制。</li>
        <li><strong>可控采集</strong>：视频仅捕获选定通话窗口（请保持窗口可见）；主窗口、灵动岛与托盘支持书签、截帧、暂停、继续与停止。</li>
        <li><strong>格式与分轨</strong>：音频支持 WAV / MP3 / M4A / FLAC / Ogg Opus（48 kHz，基于 <a href="https://github.com/lostromb/concentus">Concentus</a>），可选左右分轨；视频支持 MP4 / WMV、15–30 fps、360p–1080p。</li>
        <li><strong>命名与恢复</strong>：默认 <code>{日期}_{联系人}</code>（支持 <code>{年}</code>、<code>{月}</code>、<code>{日}</code>、<code>{时间}</code>、<code>{类型}</code>）。视频每 2 分钟封装临时段，异常退出后可通过 <code>.calljot</code> 会话或「设置 → 检查录制」恢复已完成段落。</li>
      </ul>
    </td>
    <td width="48%" align="center" valign="middle">
      <img src="docs/images/recording.png" alt="录制确认预览">
    </td>
  </tr>
</table>

<details>
<summary>状态提醒与工作区定制</summary>

- 灵动岛与托盘按优先级提示磁盘余量不足、窗口最小化、画面停滞与音画偏差（可选 250 / 500 / 1000 ms 阈值）。
- 支持全局快捷键（默认关闭）、高对比度模式、更完整的英文界面与无障碍标签，以及紧凑 / 迷你录音台 / 无边框窗口模式。
- 默认采用无水印的 **原生 Win11 Fluent** 风格，在「外观」页提供 4 种纯中性设计语言（`Fluent 原生` / `扁平极简` / `暖白笔记` / `工作台`）与实时微型预览卡片，同时支持自定义背景图和多种系统材质。

<p align="center">
  <img src="docs/images/appearance.png" width="88%" alt="声笺外观与界面风格预览">
</p>

</details>

### 2. 录制库、跨通话回顾与逐字稿导出

- **录制库管理**：首次打开自动索引目录内媒体至本机 SQLite（保留原文件与旧 JSON）。支持全文搜索、重命名、移动、重新关联、外部媒体导入、裁剪合并转码、历史 WAV 无损压缩及回收站。
- **六色标组合筛选**：条目支持六种色标、标签、收藏与置顶，漏斗按钮可与搜索词、录制状态叠加筛选。
- **联系人与跨通话回顾**：按 `Ctrl+K` 直达已建档联系人时间线；在「资料库管理」生成本机日报 / 周报、编辑记忆卡片、追踪承诺与关键数字归一化变化（千分位、万元 / 亿元），或按项目与日历打包报告。
- **持久化本机语义检索**：支持调用本机 Ollama 嵌入模型（`127.0.0.1:11434`），向量按版本、分句和文本摘要缓存在本机 SQLite；编辑分句自动失效重算，删除、保护、回收或加密的通话自动级联清理，缺模型时自动回退关键词检索。
- **逐字稿与多格式导出**：支持逐句编辑、说话人标注、批注收藏、试验性本机说话人分组与不可变版本恢复，点击有时码句子联动回听（需新版播放器插件）。可导出 Markdown、Word、图片型 PDF、JSON、CSV、SRT、VTT，或经确认归档至 Obsidian / Logseq 笔记库、本机[思源笔记](https://github.com/siyuan-note/siyuan/blob/master/docs/API.zh-CN.md)以及 Notion / 飞书文档。

<table>
  <tr>
    <td width="50%" align="center"><img src="docs/images/library.png" alt="录制库与六色标筛选"><br><sub>录制库与六色标组合筛选</sub></td>
    <td width="50%" align="center"><img src="docs/images/transcript.png" alt="逐字稿与摘要视图"><br><sub>逐字稿、摘要与分句批注</sub></td>
  </tr>
</table>

### 3. 多引擎本地与远程 AI 转写

- **内置 Whisper**：支持 Tiny、Base、Small、Medium、Large v3 Turbo 与 Large v3（含 Q5 量化），可从 [Hugging Face 官方源](https://huggingface.co/ggerganov/whisper.cpp/tree/main)、镜像或本地文件导入并校验 SHA-256；支持 CPU（1–4 并发）、Vulkan 与 CUDA 13 加速包（可配置显存预留）以及灵动岛双语实时字幕。
- **可选中文引擎（SenseVoice / FunASR）**：基于 `sherpa-onnx` 进程隔离调用，支持按需校验导入 **SenseVoiceSmall**（中/粤/英/日/韩，词元级时码）与 **Paraformer (WSChuan)**（中文/川话）；权重与运行库均不随安装包分发，导入与每次启动均校验 SHA-256。
- **队列与任务控制**：支持持久化任务队列、拖拽与置顶/置底/上移/下移排序、暂停恢复与断点续转；录制期间优先让出资源。
- **远程与本机接口**：语音转写兼容 OpenAI `/audio/transcriptions`（自动转 16 kHz PCM16 并按 &lt;20 MiB 分片，不上传视频画面）；摘要兼容 `/chat/completions`，支持 Ollama（默认 11434）与 [LM Studio](https://lmstudio.ai/docs/developer/rest/list)（默认 1234）本机模型发现。所有外部请求均须先确认目标与内容范围，API Key 由 Windows DPAPI 加密。

---

## 插件中心

内置**插件市场**，支持实时搜索、按分类/已安装状态筛选、稳定与测试通道切换以及一键批量更新：

<p align="center">
  <img src="docs/images/plugins.png" width="90%" alt="声笺插件市场">
</p>

| 插件包 | 功能 |
| --- | --- |
| `CallJot.AudioPlayer.zip` | 波形定位、0.5×–2× 倍速、A/B 循环、书签与断点续播 |
| `CallJot.VideoPlayer.zip` | MP4 / WMV 回放、画面缩放、外挂字幕、画中画与 A/B 剪辑 |
| `CallJot.AI.zip` | 本地 Whisper、可选 SenseVoice/FunASR、远程转写、实时双语字幕、流式摘要与模板 |
| `CallJot.Notion.zip` | 预览确认后，将整理内容追加到已授权的 Notion 页面 |
| `CallJot.FeishuNotes.zip` | 预览确认后，将整理内容追加到已授权的飞书新版文档 |
| `CallJot.StatusAdapter.zip` | 示例状态适配器，在通话诊断页展示匿名状态 |
| `CallJot.TextCleanup.zip` | 示例文本处理器，整理逐字稿空格并预览修订 |

- **签名与通道**：安装时自动校验 `release-index.json` 的 ECDSA 签名、SHA-256、接口版本与 x64 架构；默认稳定通道，可切换至签名 `-preview` 测试通道。
- **离线安装**：将插件 ZIP 与对应版本的 `release-index.json` 置于同一目录即可导入（仅 ZIP 时须与主程序目录 `plugins.sha256` 一致）。
- **安全边界**：应用内签名校验不代替 Windows Authenticode 证书；插件在主程序进程内运行，请仅安装可信发布包。

---

## 隐私与加密

| 机制 | 保护范围 | 关键边界 |
| --- | --- | --- |
| **完全离线模式** | 阻止一切官方外部联网请求 | 仅放行本地处理与本机回环 AI 服务 |
| **隐私模式 / Windows Hello** | 一键隐藏界面并锁定访问 | 设置损坏仍保留验证；不加密磁盘文件 |
| **普通 ZIP 备份** | 媒体、索引、转写、书签与可移植设置 | **未加密**；不含 API Key、模型、插件和加密库密文 |
| **加密备份 (`.cjvault`)** | AES-256-GCM 认证加密导出 | 口令遗失无法重置，恢复后为明文 |
| **本机加密库 (`.cjseal`)** | 单通电话独立密钥，支持口令与恢复码双解密 | 校验密文后移除普通库原件、检索索引与向量缓存，密文存于 `%LOCALAPPDATA%\CallJot\Private` |

---

## 兼容性与数据边界

声笺通过只读 UI Automation 检测通话窗口；以下列出当前版本实际验证范围：

| 客户端或能力 | 当前验证范围 | 说明 |
| --- | --- | --- |
| 微信 4.2.1.52 | 已检查空闲窗口 | 默认启用；真实通话尚待授权验证；纯音频宽限期内换窗且账号一致可延续原录制 |
| QQ NT 9.9.38.55173 | 已在真实单人语音与视频通话核对窗口与控件 | 试验开关，默认关闭；标题为「语音通话」/「视频通话」，挂断按钮为「退出通话」，视频开关为「开启视频」/「关闭视频」；联系人自动识别与双路并发录制仍待实测 |
| 腾讯会议、飞书、钉钉 | 窗口与信号规则测试 | 未实测客户端版本，默认关闭 |
| Discord、Teams | 窗口、操作与计时规则测试 | 未实测客户端版本，仅尝试 `Discord.exe` / `ms-teams.exe`，默认关闭 |
| 本机 Whisper Base / Windows OCR | 合成样本验证 | 译文与 OCR 均需人工核对；OCR 仅处理手动选中的已保存截图 |
| SenseVoiceSmall / Paraformer | 离线基准评估与模拟导入/校验测试 | 需用户自行导入运行库与权重，真实多口音通话效果待实测 |

<details>
<summary>识别规则调整与本机数据位置</summary>

识别异常时可在「通话识别诊断」导出脱敏报告或控件指纹，或将 [weixin.rules.json](src/CallJot/Detection/weixin.rules.json) / [qq.rules.json](src/CallJot/Detection/qq.rules.json) 复制到 `%LOCALAPPDATA%\CallJot\` 调整。

| 内容 | 默认位置 |
| --- | --- |
| 录制文件 | Windows「文档」下的 `CallJot\Recordings` |
| 设置 / 资料库 / 回收站 | `%LOCALAPPDATA%\CallJot\` 下的 `settings.json`、`library.db`、`Trash` |
| 插件 / 本地模型 / 推理运行库 / 加密库 | `%LOCALAPPDATA%\CallJot\` 下的 `Plugins`、`Models`、`Inference`、`Private` |

首次运行会迁移旧 `WeChatCallRecorder` 目录数据并保留原件，建议提前备份。

</details>

---

## 开发与发布

```powershell
# 构建与测试（Windows 11 x64，.NET 10 SDK）
dotnet build CallJot.sln -c Release
dotnet run --project tests/CallJot.Tests/CallJot.Tests.csproj -c Release --no-build -- --filter 'TestCategory!=InteractiveDesktop' --report-trx
dotnet run --project tests/CallJot.Tests/CallJot.Tests.csproj -c Release --no-build -- --filter 'TestCategory=InteractiveDesktop'

# 打包标准版、精简版与 7 个插件（输出至 artifacts/）
.\packaging\Build-Installer.ps1 -Both
.\packaging\Test-Packages.ps1
```

- **插件开发**：契约位于 `src/CallJot.Contracts`（x64、.NET 10、API 1），参考 [状态适配器](plugins/StatusAdapter/StatusAdapterPlugin.cs) 与 [文本处理器](plugins/TextCleanup/TextCleanupPlugin.cs)。
- **签名发布**：推送与项目版本一致的 `v*` 标签后，GitHub Actions 自动完成构建、测试、安装包演练，并在受标签限制的 `release-signing` 环境中由 `packaging/Sign-Release.mjs` 生成签名清单 `release-index.json` 与 `SHA256SUMS`，发布正式 Release（公钥嵌入主程序，本地构建无需私钥）。

---

## 许可证与致谢

原创代码与资源采用 [MIT 许可证](LICENSE)。感谢以下开源项目与资源：

[Windows App SDK](https://github.com/microsoft/WindowsAppSDK) · [NAudio](https://github.com/naudio/NAudio) · [Whisper.net](https://github.com/sandrohanea/whisper.net) · [whisper.cpp](https://github.com/ggml-org/whisper.cpp) · [Whisper](https://github.com/openai/whisper)（[许可证](plugins/AI/Models/Whisper.LICENSE)） · [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) · [SenseVoice](https://huggingface.co/FunAudioLLM/SenseVoiceSmall) · [Concentus](https://github.com/lostromb/concentus) · [Motion Prompt](https://github.com/showheyohtaki/motion-prompt) · [中文动效库](https://github.com/sadjjk/motion-prompt-zh)
