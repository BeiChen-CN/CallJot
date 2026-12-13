using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using CallJot.Shell;
using CallJot.Settings;
using CallJot.Storage;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace CallJot.Transcription;

internal sealed class TranscriptionWindow : Window
{
    private readonly CancellationTokenSource cancel = new();
    private readonly TextBlock status = new() { Text = "正在加载本地语音模型…", TextWrapping = TextWrapping.Wrap };
    private readonly TextBox text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, IsReadOnly = true, Padding = new(14), FontSize = 15 };
    private readonly ProgressBar bar = new() { IsIndeterminate = true };
    private readonly Button copy = new() { Content = "复制文字", IsEnabled = false };
    private readonly Button save = new() { Content = "另存为 TXT", IsEnabled = false };
    private readonly Button close = new() { Content = "取消转写" };
    private bool closed;
    internal Task Completion { get; }
    internal bool ClosedByUser => closed;
    internal string SourcePath { get; }

    internal ModelSettings Settings { get; }

    internal TranscriptionWindow(RecordingFile file, ModelSettings settings)
    {
        Settings = settings;
        Title = "AI 转文字";
        SourcePath = file.Path;
        save.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        bar.Foreground = DesktopWindow.Brush("Accent");
        text.CornerRadius = new CornerRadius(10);
        status.Foreground = DesktopWindow.Brush("Subtle");
        var panel = new Grid { Padding = new(22), RowSpacing = 12, Background = DesktopWindow.Brush("PageBrush") };
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            panel.RowDefinitions.Add(new RowDefinition { Height = height });
        panel.Children.Add(new TextBlock { Text = file.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 18, TextTrimming = TextTrimming.CharacterEllipsis });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10 };
        actions.Children.Add(copy);
        actions.Children.Add(save);
        actions.Children.Add(close);
        foreach (var control in new FrameworkElement[] { status, bar, text, actions })
        {
            Grid.SetRow(control, panel.Children.Count);
            panel.Children.Add(control);
        }
        ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(text, "录音转写结果");
        Content = panel;
        DesktopWindow.Center(this, 740, 580);
        DesktopWindow.SetMinimumSize(this, 490, 350);
        close.Click += (_, _) => Close();
        Closed += async (_, _) =>
        {
            closed = true;
            cancel.Cancel();
            await Completion!;
            cancel.Dispose();
        };
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(text.Text);
                Clipboard.SetContent(data);
                Motion.CopySuccess(copy);
            }
            catch (Exception e) { status.Text = "无法复制 · " + e.Message; }
        };
        save.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(file.Name) };
                picker.FileTypeChoices.Add("文本文档", new List<string> { ".txt" });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                if (await picker.PickSaveFileAsync() is not { } target) return;
                await File.WriteAllTextAsync(target.Path, text.Text);
                status.Text = "已保存到 " + target.Path;
            }
            catch (Exception e) { status.Text = "无法保存 · " + e.Message; }
        };
        Completion = RunAsync(file.Path);
    }

    private async Task RunAsync(string path)
    {
        bool summarizing = false;
        var progress = new Progress<int>(value =>
        {
            if (closed || summarizing || bar.Visibility == Visibility.Collapsed) return;
            bar.IsIndeterminate = value == 0;
            bar.Value = value;
            status.Text = value == 0 ? "本地转写中…" : $"本地转写 · {value}%";
        });
        try
        {
            string result;
            if (Settings.Mode == ModelMode.Audio)
            {
                status.Text = $"正在通过 {Settings.Model} 转写录音…";
                result = await new ModelClient(Settings).TranscribeAsync(path, cancel.Token);
            }
            else result = await Task.Run(() => new LocalTranscriber().TranscribeAsync(path, progress, cancel.Token));
            if (closed) return;
            text.Text = result;
            copy.IsEnabled = save.IsEnabled = result.Length > 0;
            if (result.Length > 0 && Settings.Mode == ModelMode.Chat)
            {
                summarizing = true;
                bar.IsIndeterminate = true;
                status.Text = $"{Settings.Model} 整理中…";
                var summary = await new ModelClient(Settings).SummarizeAsync(result, cancel.Token);
                if (closed) return;
                text.Text = $"通话要点\r\n{summary}\r\n\r\n转写原文\r\n{result}";
            }
            status.Text = result.Length == 0 ? "未识别到语音" : "转写完成，请核对原音";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (!closed) status.Text = (summarizing ? "整理失败，已保留本地转写 · " : "转写失败 · ") + e.Message;
        }
        finally
        {
            if (!closed)
            {
                close.Content = "关闭";
                bar.Visibility = Visibility.Collapsed;
            }
        }
    }
}
