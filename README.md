<p align="center"><img src="src/CallJot/Assets/CallJot.png" width="88" alt="声笺图标"></p>
<h1 align="center">声笺 · CallJot</h1>
<p align="center">在 Windows 上录制微信通话，用书签回听重点，用本地 Whisper 转写文字。</p>
<p align="center"><a href="LICENSE">MIT 许可证</a> · <a href="https://github.com/BeiChen-CN/CallJot/releases">下载</a> · <a href="https://github.com/BeiChen-CN/CallJot/issues">反馈问题</a></p>

![声笺录音台](docs/images/studio.png)

## 开始使用

需要 **Windows 11 x64**、桌面版微信和可用的麦克风。声笺是独立的第三方桌面工具，与微信或腾讯没有隶属关系。

| 版本 | 安装版 | 便携版 | 本地转写 |
| --- | --- | --- | --- |
| 轻量版 | [下载 EXE](https://github.com/BeiChen-CN/CallJot/releases/latest/download/CallJot-Lite-Setup-win-x64.exe) | [下载 ZIP](https://github.com/BeiChen-CN/CallJot/releases/latest/download/CallJot-Lite-win-x64.zip) | 不含模型，可选下载 |
| 完整版 | [下载 EXE](https://github.com/BeiChen-CN/CallJot/releases/latest/download/CallJot-Setup-win-x64.exe) | [下载 ZIP](https://github.com/BeiChen-CN/CallJot/releases/latest/download/CallJot-win-x64.zip) | 内置 Whisper Base，离线可用 |

两版均支持录音、回听、书签和远程语音转写。轻量版不会自动下载模型，也不会自动上传录音。两版共用配置与安装目录，覆盖安装会保留已有模型。

1. 运行安装包，或将便携版完整解压后运行 `CallJot.exe`。也可按下文从源码构建。
2. 打开「设置」，选择与微信一致的麦克风和录音目录。建议佩戴耳机，避免外放回声。
3. 保持「接通时提醒录音」开启。征得所有通话参与者同意后，点击「确认录音」。选择「本次不录」、按 Esc 或关闭确认窗口都会跳过本次录音。
4. 挂断或选择「停止并保存」后，在「录音库」播放录音、添加书签或转写。首次安装默认开启「开机自启动至托盘」，可在设置中关闭。

关闭主窗口后程序留在系统托盘。左键点击托盘图标打开快捷面板，右键可退出应用。

## 录制与回听

- 通过 Windows UI Automation 识别微信通话窗口和计时控件。接通后仍需手动确认，不回录确认前的声音。
- 使用 WASAPI 采集微信进程树播放的声音与所选麦克风，混合为 48 kHz、16 位、双声道 WAV。微信进程内的其他声音和麦克风拾取的环境音也可能被录入。
- 屏幕上的灵动岛可查看时长、标记重点、停止录音。可在「设置 → 录音灵动岛」调整位置、大小和样式。
- 内置播放器支持波形定位、0.5× 至 2× 倍速、A/B 循环、时间书签与断点续播。空格切换播放，左右方向键跳转 10 秒，Esc 收起播放器。

![深色模式下的波形播放器和时间书签](docs/images/player.png)

截图使用合成音频，示例文件名仅用于展示。

## AI 与隐私

轻量版需要本地转写时，可在「AI 转写」页点击「下载模型」，确认后从 Hugging Face 下载约 141 MiB 的 Whisper Base 多语言模型，校验成功后保存到 `%LOCALAPPDATA%\WeChatCallRecorder\Models\ggml-base.bin`。也可手动将模型放在 `CallJot.exe` 旁的 `Models` 文件夹。使用「本地转写 + AI 整理文字」也需要该模型。

仅使用远程语音转写无需本地模型。在「AI 设置」选择「远程语音转写」，填写 OpenAI 兼容服务的基础地址（例如 `https://api.openai.com/v1`）或完整接口地址、模型名称和 API Key。

| 模式 | 数据处理 | 兼容接口 |
| --- | --- | --- |
| 仅本地 Whisper | 音频和转写文字均在本机处理 | 无需密钥 |
| 本地转写 + AI 整理文字 | 仅发送识别出的文字 | `/chat/completions` |
| 远程语音转写 | 发送所选 WAV 文件 | `/audio/transcriptions` |

每次发送前都会显示目标服务和数据范围，可改用本地转写。请先核实服务商的数据处理条款并取得授权。密钥通过 Windows DPAPI 按当前用户和服务地址加密保存。录音与导出的 TXT 文件本身未加密，请妥善保管。

为兼容旧版，声笺沿用以下数据路径。

| 内容 | 位置 |
| --- | --- |
| 默认录音 | Windows「文档」下的 `WeChatCallRecorder\Recordings` |
| 用户设置 | `%LOCALAPPDATA%\WeChatCallRecorder\settings.json` |
| 书签和播放进度 | `%LOCALAPPDATA%\WeChatCallRecorder\Playback` |

## 通话未识别时

微信版本或窗口结构变化可能影响识别。请恢复通话窗口，确保微信与声笺以相同权限运行，打开「通话识别诊断」检查窗口和计时控件是否可见。计时控件连续两次就绪后，才会确认接通。

提交问题时建议附上 Windows 与微信版本、复现步骤及脱敏后的诊断报告。报告包含进程编号和采样时间，分享前请检查内容。不要上传通话录音、密钥或个人设置文件。

## 从源码构建

在 Windows 11 x64 上安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，在仓库根目录打开 PowerShell。

```powershell
dotnet build CallJot.sln -c Release
dotnet run --project tests/CallJot.Tests/CallJot.Tests.csproj -c Release --no-build
dotnet run --project src/CallJot/CallJot.csproj -c Release --no-build
```

首次构建会从 NuGet 还原依赖，下载并校验约 141 MiB 的 [Whisper Base 模型](https://huggingface.co/ggerganov/whisper.cpp/blob/main/ggml-base.bin)。也可提前将 `ggml-base.bin` 放到 `src/CallJot/Models/`。模型未纳入 Git，SHA-256 应为 `60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe`。

### 生成发布包

```powershell
# 轻量版，无需下载模型
.\packaging\Build-Installer.ps1 -Lite
# 完整版
.\packaging\Build-Installer.ps1
```

只构建轻量版可直接运行 `dotnet build CallJot.sln -c Release -p:IncludeWhisperModel=false`。打包脚本会下载并校验 NSIS 编译器，也可用 `-Compiler` 指定本机 `makensis.exe`。安装包和便携包均生成在 `artifacts/` 下，包含 .NET 运行时和 Windows App SDK。轻量版文件名带有 `Lite`。

## 许可证

声笺的原创代码与资源采用 [MIT 许可证](LICENSE)。使用、修改或分发时，请保留版权声明和许可文本。第三方组件、模型和动效沿用各自的许可证与署名。

## 技术与致谢

- [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) 提供桌面界面和窗口材质。
- [NAudio](https://github.com/naudio/NAudio) 提供音频采集、混音与波形读取。
- [Whisper.net](https://github.com/sandrohanea/whisper.net)、[whisper.cpp](https://github.com/ggml-org/whisper.cpp) 和 [OpenAI Whisper](https://github.com/openai/whisper) 提供本地转写。模型许可见 [Whisper.LICENSE](src/CallJot/Models/Whisper.LICENSE)。
- 部分交互动效参考 [Motion Prompt](https://github.com/showheyohtaki/motion-prompt) 与[中文动效库](https://github.com/sadjjk/motion-prompt-zh)，相应代码保留了作者署名和许可声明。
