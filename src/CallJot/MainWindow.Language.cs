using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private void ApplyExtendedLanguage(bool en)
    {
        // Title bar & Library stats
        AppTitle.Title = en ? "CallJot" : "声笺";
        StatFilesLabel.Text = en ? "Recordings" : "录制文件";
        StatDurationLabel.Text = en ? "Total duration" : "总时长";
        ToolTipService.SetToolTip(StatDurationCard, en ? "Counts playable recordings only" : "仅计算可读取的录音");
        StatSizeLabel.Text = en ? "Disk usage" : "占用空间";

        // Library filter & sort ComboBox items (preserve selected indices!)
        int filterIdx = Filter.SelectedIndex;
        int sortIdx = SortOrder.SelectedIndex;
        string[] filterItems = en
            ? ["All status", "Saved", "Interrupted", "Unreadable", "Missing", "Text only"]
            : ["全部状态", "已保存", "中断", "不可读取", "文件缺失", "仅文字"];
        string[] sortItems = en
            ? ["Newest first", "Oldest first", "Longest first", "Largest first"]
            : ["最新优先", "最早优先", "时长最长", "文件最大"];
        updating = true;
        if (Filter.Items.Count == filterItems.Length)
            for (int i = 0; i < filterItems.Length; i++) Filter.Items[i] = filterItems[i];
        if (SortOrder.Items.Count == sortItems.Length)
            for (int i = 0; i < sortItems.Length; i++) SortOrder.Items[i] = sortItems[i];
        Filter.SelectedIndex = filterIdx;
        SortOrder.SelectedIndex = sortIdx;
        updating = false;

        // Transcript
        MoreTranscript.Content = en ? "More" : "更多";
        ExportTranscript.Content = en ? "Export" : "导出";
        SummaryHeading.Text = en ? "Summary" : "摘要";
        CopySummary.Content = en ? "Copy" : "复制";
        SummaryToggle.Content = SummaryScroll.Visibility == Microsoft.UI.Xaml.Visibility.Visible
            ? (en ? "Collapse" : "收起") : (en ? "Expand" : "展开");

        // AI Welcome
        AiWelcomeTitle.Text = en ? "Turn calls into text" : "把通话变成文字";
        AiWelcomeDesc.Text = en
            ? "Install the AI transcription plugin to use local Whisper, SenseVoice / FunASR, or remote services."
            : "安装 AI 转写插件，按需使用本地 Whisper、SenseVoice / FunASR 中文引擎或远程服务。";
        AiChipWhisper.Text = en ? "Local Whisper" : "本地 Whisper";
        AiChipRemote.Text = en ? "Remote API / Ollama" : "远程 API / 本机 Ollama";
        AiWelcomeBtn.Content = en ? "Open Plugins" : "打开插件中心";

        // Plugins
        PluginChannel.Content = current.Settings.PreviewPlugins
            ? (en ? "Preview channel" : "测试通道") : (en ? "Stable channel" : "稳定通道");

        // About
        UpdateBannerLink.Content = en ? "View release" : "查看发布页";
        AboutRulesLabel.Text = en ? "Call detection rules" : "通话识别规则";
        AboutEnvLabel.Text = en ? "Environment" : "运行环境";
        AboutComponentsLabel.Text = en ? "Installed components" : "已安装组件";
        AboutManagePluginsBtn.Content = en ? "Manage plugins" : "管理插件";
        AboutPrivacyLabel.Text = en ? "Data & privacy" : "数据与隐私";
        AboutPrivacyDesc.Text = en
            ? "Every recording requires confirmation. Media files are stored locally unencrypted. Remote AI requests ask before sending."
            : "录制前需确认。音视频保存在本机，文件本身未加密。本地转写无需上传，远程转写和 AI 整理会在发送前询问。";
        AboutOpenFolderBtn.Content = en ? "Open recordings folder" : "打开录制目录";
        AboutOpenDiagBtn.Content = en ? "Call diagnostics" : "通话识别诊断";
        AboutProjectLabel.Text = en ? "Project & support" : "项目与支持";
        AboutLinkHome.Content = en ? "Homepage" : "项目主页";
        AboutLinkReleases.Content = en ? "Releases" : "更新日志";
        AboutLinkIssues.Content = en ? "Report issue" : "反馈问题";
        AboutLinkLicense.Content = en ? "MIT License" : "MIT 许可";
        AboutCopyright.Text = en
            ? "© 2026 BeiChen-CN  ·  Independent open-source project, not affiliated with any messaging vendor."
            : "© 2026 BeiChen-CN  ·  独立开源项目，与所涉通讯/会议软件无隶属关系。";
        AboutCreditsExpander.Header = en ? "Open-source credits" : "开源致谢";

        // Appearance
        LookLayoutBtn.Content = en ? "Layout & motion" : "布局与动效";
        PreviewMotion.Content = en ? "Test motion" : "试播动效";
        ToolTipService.SetToolTip(PreviewMotion, en ? "Preview micro-interactions with current speed and intensity" : "按当前速度与强度预览微交互动效");
        ImportTheme.Content = en ? "Import theme" : "导入主题";
        ExportThemeBtn.Content = en ? "Export theme" : "导出主题";
        Look.ApplyLanguage(en);
        ApplyPluginLanguage(en);

        // Settings
        BasicSettingsHeading.Text = en ? "General" : "基础设置";
        StartupTitle.Text = en ? "Launch to tray at sign-in" : "开机自启动至托盘";
        RecordingStorageHeading.Text = en ? "Recording & storage" : "录制与存储";
        ShortcutsTitle.Text = en ? "Global shortcuts" : "全局快捷键";
        ShortcutsBtn.Content = en ? "Configure" : "配置快捷键";
        RecoveryTitle.Text = en ? "Recording recovery" : "录制恢复";
        RecoveryBtn.Content = en ? "Check" : "检查录制";
        if (RecoveryStatus.Text is "检查中断的录制段" or "Inspect interrupted segments" or "暂无待恢复项目" or "No interrupted recordings")
            RecoveryStatus.Text = en ? (RecoveryStatus.Text.Contains("暂无") || RecoveryStatus.Text.Contains("No ") ? "No interrupted recordings" : "Inspect interrupted segments")
                : (RecoveryStatus.Text.Contains("暂无") || RecoveryStatus.Text.Contains("No ") ? "暂无待恢复项目" : "检查中断的录制段");
        OfflineTitle.Text = en ? "Full offline mode" : "完全离线模式";
        OfflineHint.Text = en
            ? "Blocks external requests while allowing local transcription and loopback AI services."
            : "阻止外部请求，允许本地转写与本机 AI 服务。";
        FormatTitle.Text = en ? "Format & filename" : "格式与文件名";
        MicSettingTitle.Text = en ? "Microphone" : "麦克风";
        ToolTipService.SetToolTip(MicSettingTitle, en ? "Use the same microphone as your call app" : "建议与通话应用使用同一麦克风");
        FolderSettingTitle.Text = en ? "Save folder" : "保存目录";
        AiSettingTitle.Text = en ? "AI transcription" : "AI 转写";
        AiSettingsBtn.Content = en ? "AI settings" : "AI 设置";
        AppearanceSettingTitle.Text = en ? "Appearance" : "外观";
        AppearanceSettingsBtn.Content = en ? "Customize" : "个性化";
        PrivacyPreviewHeading.Text = en ? "Privacy & previews" : "隐私与预览";
        PrivacyModeTitle.Text = en ? "Privacy mode" : "隐私模式";
        PreviewPromptTitle.Text = en ? "Confirmation prompt" : "录制确认窗口";
        IslandSettingTitle.Text = en ? "Recording island" : "录音灵动岛";
        CustomizeIslandBtn.Content = en ? "Customize" : "自定义";
        AutomationProperties.SetName(CustomizeIslandBtn, en ? "Customize recording island" : "自定义灵动岛");
        DiagSettingTitle.Text = en ? "Call diagnostics" : "通话识别诊断";
        DiagOpenBtn.Content = en ? "Open" : "打开";

        // Privacy cover
        PrivacyHeading.Text = en ? "Privacy mode" : "隐私模式";
        UnlockButton.Content = en ? "Unlock" : "返回应用";
        RefreshAbout();
        UpdateModelStatus();
        RefreshFilterChips();
        FilterFiles();
    }
}
