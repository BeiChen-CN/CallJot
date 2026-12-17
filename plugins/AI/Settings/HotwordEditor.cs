using CallJot.Plugins;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace CallJot.Settings;

internal sealed class HotwordEditor : StackPanel
{
    private readonly TextBox terms = new()
    {
        Header = "全局热词（每行一个）", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        MinHeight = 88, MaxHeight = 160, PlaceholderText = "人名、产品名或专业术语"
    };
    private readonly Button import = new() { Content = "合并导入 TXT" };
    private readonly Button export = new() { Content = "导出 TXT" };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Visibility = Visibility.Collapsed };

    internal string Value => Hotwords.Normalize(terms.Text);

    internal HotwordEditor(Window owner, string initial, IPluginServices services)
    {
        Spacing = 8;
        terms.Text = initial;
        ScrollViewer.SetVerticalScrollBarVisibility(terms, ScrollBarVisibility.Auto);
        terms.BeforeTextChanging += (_, _) => feedback.Visibility = Visibility.Collapsed;
        Children.Add(terms);
        Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Foreground = PluginUi.Brush("Subtle"), FontSize = 13,
            Text = $"自动去重，每词最多 {Hotwords.MaxTermLength} 字，含转写提示词共 {Hotwords.MaxPromptLength} 字。远程转写会发送全部热词。导入限 UTF-8，最多 {Hotwords.MaxFileBytes / 1024} KB。"
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(import);
        actions.Children.Add(export);
        Children.Add(actions);
        Children.Add(feedback);
        import.Click += async (_, _) => await TransferAsync(owner, true, PluginAccess.Capture(services));
        export.Click += async (_, _) => await TransferAsync(owner, false, PluginAccess.Capture(services));
    }

    private async Task TransferAsync(Window owner, bool importing, PluginAccess access)
    {
        import.IsEnabled = export.IsEnabled = terms.IsEnabled = false;
        feedback.Visibility = Visibility.Collapsed;
        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
            var words = Value;
            if (importing)
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".txt");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
                if (await picker.PickSingleFileAsync() is not { } source || !access.Active) return;
                NetworkPolicy.RequireLocal(source.Path);
                var incoming = await Hotwords.ImportAsync(source.Path);
                var merged = Hotwords.Normalize(words + "\n" + incoming);
                terms.Text = merged;
                feedback.Text = words == merged ? "没有新热词。" : "已合并去重，保存设置后生效。";
            }
            else
            {
                if (words.Length == 0) throw new ArgumentException("请先填写热词。");
                var picker = new FileSavePicker { SuggestedFileName = "CallJot-热词" };
                picker.FileTypeChoices.Add("文本文档", new List<string> { ".txt" });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
                if (await picker.PickSaveFileAsync() is not { } target || !access.Active) return;
                NetworkPolicy.RequireLocal(target.Path);
                await File.WriteAllTextAsync(target.Path, words);
                feedback.Text = "已导出到 " + target.Path;
            }
            feedback.Foreground = PluginUi.Brush("Subtle");
            feedback.Visibility = Visibility.Visible;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            feedback.Text = (importing ? "无法导入 · " : "无法导出 · ") + e.Message;
            feedback.Foreground = PluginUi.Brush("Danger");
            feedback.Visibility = Visibility.Visible;
        }
        finally { import.IsEnabled = export.IsEnabled = terms.IsEnabled = true; }
    }
}
