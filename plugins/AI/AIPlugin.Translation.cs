using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Plugins;

internal sealed partial class AIPlugin : ITranscriptTranslator
{
    public async Task<TranscriptLine[]?> TranslateAsync(RecordingFile file, TranscriptVersion original, CancellationToken token)
    {
        if (current != null || control.Recording || shuttingDown) throw new InvalidOperationException("请等待当前任务结束。");
        if (file.MediaId != original.MediaId || file.RecordingId != original.RecordingId || original.Lines.Length == 0)
            throw new InvalidDataException("请先选择带分句的转写版本。");
        var languages = new[] { "英语", "简体中文", "日语", "韩语", "法语", "德语", "西班牙语" };
        var language = new ComboBox { Header = "目标语言", ItemsSource = languages, SelectedIndex = 0, IsEnabled = false };
        var service = settings.Service(ModelMode.Chat);
        var local = Negotiate(SpeechFeatures.EnglishTranslation | SpeechFeatures.Cancellation);
        var remote = new CheckBox { Content = "使用已配置的摘要接口逐句翻译", IsEnabled = service.Enabled };
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var options = new ContentDialog { Title = "生成双语稿", Content = new StackPanel { Width = 395, Spacing = 10, Children = { remote, language, notice } },
            PrimaryButtonText = "本地翻译", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        void Scope()
        {
            bool send = language.IsEnabled = remote.IsChecked == true;
            if (!send) language.SelectedIndex = 0;
            options.PrimaryButtonText = send ? "同意发送分句文字" : "本地翻译";
            options.IsPrimaryButtonEnabled = send ? !NetworkPolicy.Offline || ModelSettings.IsLocalEndpoint(service.Request(ModelMode.Chat).Endpoint()) : file.Playable && local != null;
            notice.Text = send ? $"{service.Request(ModelMode.Chat).Endpoint()} · {service.Model}\n分别发送本版本的 {original.Lines.Length} 句原文，不附带音频、姓名字段、时码或批注。可能产生费用。" :
                local == null ? "请在模型管理中安装或切换到支持英文翻译的模型，如 Whisper Base。Turbo 仅支持转写。" :
                "本机 Whisper 只翻译为英文。按原始声道和时间段从音频翻译，无法识别的句子保留原文并标注。";
        }
        remote.Click += (_, _) => Scope();
        Scope();
        if (await ShowAsync(options, token) != ContentDialogResult.Primary || control.Recording || shuttingDown) return null;
        var result = original.Lines.ToArray();
        if (remote.IsChecked != true)
        {
            TranscriptQueue.VerifyFile(file);
            return await Task.Run(() => new LocalTranscriber(models).TranslateIntervalsAsync(file.Path, result, token), token);
        }
        string target = languages[language.SelectedIndex];
        var request = service.Request(ModelMode.Chat) with { SummaryPreset = "自定义", SummaryTemplates = new()
            { ["自定义"] = $"将所给的一句通话原文翻译成{target}，只返回译文，不补充信息。保留金额、日期和否定词。" } };
        var client = new ModelClient(request);
        for (int i = 0; i < result.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var translation = await client.SummarizeAsync(result[i].Text, token);
            result[i] = result[i] with { Text = result[i].Text + "\n" + translation.Trim() };
        }
        return result;
    }
}
