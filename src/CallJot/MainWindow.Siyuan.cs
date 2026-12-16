using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Security.Cryptography;

namespace CallJot;

public sealed partial class MainWindow
{
    private CancellationTokenSource? siyuanSync;

    private async Task<bool> SyncSiyuanAsync(RecordingFile file, TranscriptVersion draft)
    {
        if (siyuanSync != null || exiting || shielded) return false;
        using var cancel = siyuanSync = new();
        try
        {
            var previous = current.Settings.Siyuan;
            var address = new TextBox { Header = "本机思源地址", Text = previous.Endpoint, IsSpellCheckEnabled = false };
            var book = new TextBox { Header = "笔记本 ID", Text = previous.Notebook, IsSpellCheckEnabled = false };
            var password = new PasswordBox { Header = "思源 API 令牌", PasswordRevealMode = PasswordRevealMode.Hidden,
                PlaceholderText = previous.EncryptedToken == null ? "请输入令牌" : "留空沿用已保存的令牌" };
            var mask = new CheckBox { Content = "遮蔽常见电话号码和证件号码", IsChecked = true };
            var remember = new CheckBox { Content = "在此 Windows 账户保存令牌", IsChecked = previous.EncryptedToken != null };
            var notice = LibraryText(NetworkPolicy.Offline ? "完全离线模式已阻止同步，可清除已保存的令牌。" : "只同步预览中的文字，不附录音、截图和批注。请检查思源自己的云同步设置。");
            var setup = new ContentDialog { Title = "同步到本机思源", Content = new StackPanel { Width = 390, Spacing = 8,
                Children = { address, book, password, remember, mask, notice } }, PrimaryButtonText = "预览", IsPrimaryButtonEnabled = !NetworkPolicy.Offline,
                SecondaryButtonText = previous.EncryptedToken == null ? "" : "清除本机令牌", CloseButtonText = "取消" };
            SiyuanSettings? destination = null;
            setup.PrimaryButtonClick += (_, e) =>
            {
                try { destination = previous.Edit(address.Text, book.Text, password.Password); }
                catch (Exception error) when (error is ArgumentException or CryptographicException) { notice.Text = error.Message; e.Cancel = true; }
            };
            var choice = await ShowDialogAsync(setup);
            password.Password = "";
            if (cancel.IsCancellationRequested) return false;
            if (choice == ContentDialogResult.Secondary)
            {
                if (await Configure(current.Settings with { Siyuan = previous.ForgetToken() })) ShowError("已清除本机令牌，思源中的文档保持不变。");
                return false;
            }
            if (choice != ContentDialogResult.Primary || destination == null) return false;
            var client = new SiyuanClient(destination, file, draft, mask.IsChecked == true);
            string info = $"{destination.Endpoint}\n笔记本 {destination.Notebook}\n{client.Title}";
            var body = LibraryText(client.Markdown);
            body.IsTextSelectionEnabled = true;
            var preview = new ContentDialog { Title = "确认同步内容", CloseButtonText = "取消", PrimaryButtonText = "同步此版本",
                DefaultButton = ContentDialogButton.Close, Content = new StackPanel { Width = 405, Spacing = 10,
                    Children = { LibraryText(info), new ScrollViewer { MaxHeight = 282, Content = body } } } };
            if (await ShowDialogAsync(preview) != ContentDialogResult.Primary || cancel.IsCancellationRequested || version != draft) return false;
            if (!await Configure(current.Settings with { Siyuan = remember.IsChecked == true ? destination : destination.ForgetToken() })) return false;
            while (!cancel.IsCancellationRequested && !NetworkPolicy.Offline && version == draft)
            {
                try
                {
                    bool created = await client.SendAsync(cancel.Token);
                    if (!cancel.IsCancellationRequested) ShowError(created ? "已同步到本机思源" : "该版本已在思源中，未重复创建。");
                    return true;
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or HttpRequestException or OperationCanceledException)
                {
                    if (cancel.IsCancellationRequested || NetworkPolicy.Offline) return false;
                    var reason = e is HttpRequestException or OperationCanceledException ? "无法连接本机思源，或未收到完整响应。" : e.Message;
                    if (!await ConfirmLibrary("思源同步未确认", reason + "\n重试会先检查是否已创建文档。", "重试")) return false;
                }
            }
            return false;
        }
        finally { siyuanSync = null; }
    }
}
