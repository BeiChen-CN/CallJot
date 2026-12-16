using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Security.Cryptography;
using System.Text;

namespace CallJot;

public sealed partial class MainWindow
{
    private CancellationTokenSource? cloudWrite;
    private async Task<bool> AppendCloudNote(ExtensionId provider, RecordingFile file, TranscriptVersion draft)
    {
        if (cloudWrite != null || shielded || exiting) return false;
        if (NetworkPolicy.Offline) { ShowError("完全离线模式下已阻止笔记同步。"); return false; }
        if (!plugins.Enabled(provider)) { Nav.SelectedItem = PluginsItem; ShowError("请先安装并启用对应的笔记插件。"); return false; }
        using var cancel = cloudWrite = new();
        try
        {
            string target = PluginCatalog.Name(provider);
            var destination = new TextBox { Header = provider == ExtensionId.Notion ? "Notion 页面 ID" : "飞书新版文档 ID" };
            var key = new PasswordBox { Header = "仅此次使用的访问令牌", PasswordRevealMode = PasswordRevealMode.Hidden };
            var summary = new CheckBox { Content = "摘要", IsEnabled = !string.IsNullOrWhiteSpace(draft.Summary), IsChecked = !string.IsNullOrWhiteSpace(draft.Summary) };
            var transcript = new CheckBox { Content = "逐字稿（省略说话人标签）" };
            var mask = new CheckBox { Content = "遮蔽常见号码", IsChecked = true };
            var setup = new ContentDialog { Title = target, CloseButtonText = "取消", PrimaryButtonText = "生成预览", IsPrimaryButtonEnabled = false,
                Content = new StackPanel { Width = 395, Spacing = 10, Children = { LibraryText("请仅授予目标文档读取和追加内容权限。令牌不落盘，操作结束即清除本机授权。也可在服务方撤销访问。"), destination, key, summary, transcript, mask } } };
            void Ready() => setup.IsPrimaryButtonEnabled = (summary.IsChecked == true || transcript.IsChecked == true) &&
                !string.IsNullOrWhiteSpace(destination.Text) && key.Password.Length > 0;
            key.PasswordChanged += (_, _) => Ready();
            destination.TextChanged += (_, _) => Ready();
            transcript.Click += (_, _) => Ready();
            summary.Click += (_, _) => Ready();
            var choice = await ShowDialogAsync(setup);
            string token = key.Password;
            key.Password = "";
            if (choice != ContentDialogResult.Primary || cancel.IsCancellationRequested) return false;
            string id = destination.Text.Trim();
            var body = TranscriptExport.Prepare(file, draft, ".md", new ExportOptions { IncludeSummary = summary.IsChecked == true,
                Transcript = transcript.IsChecked == true, SpeakerLabels = false, IncludeNotes = false, Metadata = false,
                IncludeBookmarks = false, MaskNumbers = mask.IsChecked == true }).Text;
            string marker = "CallJot-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(draft.Id + body)))[..24];
            if (!await ConfirmLibrary($"确认追加到{target}？", $"目标文档 {id}\n将查询现有段落以避免重复，随后追加下列文字和去重标记。\n\n{body}\n{marker}", "确认发送")) return false;
            var plugin = plugins.Load<INoteSync>(provider);
            while (!cancel.IsCancellationRequested && plugins.IsActive(provider, plugin) && version == draft)
            {
                try
                {
                    bool created = await plugin.AppendAsync(id, token, body, marker, cancel.Token);
                    if (!cancel.IsCancellationRequested) ShowError(created ? "已追加到指定文档" : "该内容已同步，未重复追加。");
                    return true;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
                {
                    if (cancel.IsCancellationRequested || NetworkPolicy.Offline) return false;
                    if (!await ConfirmLibrary("同步未确认", "请核对目标文档、令牌权限和网络连接。重试时先检查已有标记。", "重试")) return false;
                }
            }
            return false;
        }
        finally { cloudWrite = null; }
    }
}
