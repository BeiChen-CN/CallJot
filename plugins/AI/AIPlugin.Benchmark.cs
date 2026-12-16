using CallJot.Storage;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Plugins;

internal sealed partial class AIPlugin
{
    private Task BenchmarkAsync(RecordingFile file) => RunAsync("本地模型测试失败", async token =>
    {
        var model = models.Selected;
        if (models.Find(model) == null)
            throw new InvalidOperationException("请先在模型管理中安装本地 Whisper 模型。测试不会自动下载。");
        var reference = new TextBox
        {
            Header = "参考逐字稿（可选）", PlaceholderText = "请粘贴纯文字，去掉时间戳和说话人标签。",
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 100, MaxHeight = 180,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        ScrollViewer.SetVerticalScrollBarVisibility(reference, ScrollBarVisibility.Auto);
        string channels = file.SplitChannels == true ? "双轨分别转写" : "混合音轨";
        var confirm = new ContentDialog
        {
            Title = "本地模型性能测试", PrimaryButtonText = "开始测试", CloseButtonText = "取消",
            Content = new StackPanel { Spacing = 10, Children =
            {
                new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"Whisper {model.Name} · {channels}\n{file.Name} · {file.Duration}" },
                new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "只在本机转写整段录制。测试不使用热词、降噪或音量均衡，不上传、不保存任务和文字。" },
                reference,
                new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"字错率忽略大小写、标点和空白。参考稿和识别结果各限 {ModelBenchmark.ComparisonLimit} 字，超出时只测性能。" }
            } }
        };
        if (await ShowAsync(confirm, token) != ContentDialogResult.Primary) return;
        string text = reference.Text;
        if (!available.TryGetValue(file.MediaId, out var latest) || latest.RecordingId != file.RecordingId)
            throw new IOException("录制已移除或暂不可用。");
        workspace.PauseState(control);
        if (!control.Recording) workspace.Status($"正在校验 Whisper {model.Name}…");
        var verification = ProgressFor<long>(token, bytes =>
        {
            if (!control.Recording && !control.Manual) workspace.Status($"正在校验 Whisper {model.Name}", (int)(bytes * 100 / model.Bytes));
        });
        var progress = ProgressFor<int>(token, value =>
        {
            if (!control.Recording && !control.Manual) workspace.Status($"正在测试 Whisper {model.Name} · {value}%", value);
        });
        ModelBenchmark.Report report;
        try
        {
            report = await Task.Run(() => ModelBenchmark.RunAsync(models, model, file, text, control, verification, progress, token), token);
        }
        finally
        {
            stage++;
            control.Set(manual: false);
            workspace.PauseState(null);
        }
        token.ThrowIfCancellationRequested();
        string quality = report.Text.ErrorRate is { } rate ? $"字错率（CER）　{rate:P2}" :
            report.Text.TooLong ? "文字超出比较上限，未计算字错率" : "未提供有效参考稿，未计算字错率";
        string status = report.Text.Characters == 0 ? "未识别到语音" : "已完成";
        string summary = $"{file.Name} · {channels}\nWhisper {report.Model.Name} · {report.Backend} · {status}\n" +
            (report.Notice == null ? "" : report.Notice + "\n") +
            (report.Paused ? "测试曾暂停，耗时包含等待时间。建议空闲时重测。\n" : "") +
            $"\n录制时长　{report.Audio.TotalSeconds:F2} 秒\n转写耗时　{report.Elapsed.TotalSeconds:F2} 秒\n" +
            $"实时率（RTF）　{report.RealTimeFactor:F3}\n处理速度　{report.Speed:F2} 倍实时\n" +
            $"吞吐量　{report.CharactersPerSecond:F2} 字/秒 · 共 {report.Text.Characters} 字\n" +
            $"进程工作集采样峰值　{WhisperModel.FormatSize(report.PeakBytes)}\n{quality}\n\n" +
            $"RTF = 转写耗时 ÷ 录制时长，越低越快。计时含模型加载和 {report.Chunks} 个音频分片的处理，不含校验及文字比较。\n" +
            $"每 {ModelBenchmark.SampleMilliseconds} 毫秒采样整个应用的内存，含其他活动占用。加载模型和输出分句时也会采样。\n\n" +
            $"{report.Model.FileName} · {report.Model.Size}\n已校验 SHA-256\n{report.Model.Sha256}";
        workspace.Status($"本地模型测试完成 · {report.Backend} · RTF {report.RealTimeFactor:F3}", 100);
        await ShowAsync(new ContentDialog
        {
            Title = "本地模型测试报告", CloseButtonText = "关闭",
            Content = new ScrollViewer { MaxHeight = 420, Content = new TextBlock
                { Text = summary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } }
        }, token);
    });
}
