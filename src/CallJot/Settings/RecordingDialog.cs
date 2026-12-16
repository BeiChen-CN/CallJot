using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using CallJot.Shell;

namespace CallJot.Settings;

internal sealed class RecordingDialog : ContentDialog
{
    internal RecordingOptions Value { get; private set; }
    internal RecordingDialog(RecordingOptions initial)
    {
        Value = initial;
        Title = "录制设置";
        PrimaryButtonText = "保存";
        CloseButtonText = "取消";
        var stack = new StackPanel { Spacing = 14, Padding = new(0, 0, 8, 0) };
        Content = new ScrollViewer { Content = stack };
        var template = new TextBox { Header = "文件名", Text = initial.Template, MaxLength = 96, MinWidth = 360 };
        stack.Children.Add(template);
        var tokens = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (string key in new[] { "日期", "时间", "联系人", "类型", "重置" })
        {
            var button = new Button { Content = key };
            button.Click += (_, _) =>
            {
                if (key == "重置") template.Text = RecordingOptions.DefaultName;
                else
                {
                    int index = template.SelectionStart;
                    template.SelectedText = "{" + key + "}";
                    template.Select(Math.Min(index + key.Length + 2, template.Text.Length), 0);
                }
                template.Focus(FocusState.Programmatic);
            };
            tokens.Children.Add(button);
        }
        stack.Children.Add(tokens);
        stack.Children.Add(new TextBlock { Text = "也可输入 {年}、{月}、{日}，同名文件自动编号。", Style = (Style)Application.Current.Resources["Hint"] });
        var preview = new TextBlock { Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(preview);
        Grid Group(string title)
        {
            stack.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["SectionHeading"] });
            var row = new Grid { ColumnSpacing = 8 };
            stack.Children.Add(row);
            return row;
        }
        var audio = Group("音频");
        var format = Field(audio, "格式", ["WAV", "MP3", "M4A", "FLAC", "Opus"], (int)initial.Audio);
        int[] rates = [44100, 48000], bitrates = [96, 128, 192], frames = [15, 24, 30], heights = [360, 540, 720, 1080];
        var rate = Field(audio, "采样率", ["44.1 kHz", "48 kHz"], Array.IndexOf(rates, initial.OutputSampleRate));
        var bitrate = Field(audio, "码率", ["96 kbps", "128 kbps", "192 kbps"], Array.IndexOf(bitrates, initial.Bitrate));
        var codecHint = new TextBlock { Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(codecHint);
        var split = new ToggleSwitch { Header = "左右声道分轨录制", OffContent = "混合录制", OnContent = "左声道对方 · 右声道麦克风", IsOn = initial.SplitChannels };
        AutomationProperties.SetName(split, "左右声道分轨录制");
        stack.Children.Add(split);
        var voiceGain = new NumberBox { Header = "通话声音增益 (%)", Minimum = 0, Maximum = 200, Value = initial.VoiceGain, SmallChange = 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var micGain = new NumberBox { Header = "麦克风增益 (%)", Minimum = 0, Maximum = 200, Value = initial.MicGain, SmallChange = 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        stack.Children.Add(voiceGain);
        stack.Children.Add(micGain);
        var video = Group("视频");
        var container = Field(video, "视频格式", ["MP4", "WMV"], (int)initial.Video);
        var fps = Field(video, "帧率", ["15 fps", "24 fps", "30 fps"], Array.IndexOf(frames, initial.FrameRate));
        var resolution = Field(video, "分辨率", ["360p", "540p", "720p", "1080p"], Array.IndexOf(heights, initial.Height));
        var quality = new ComboBox { Header = "视频画质", ItemsSource = new[] { "省空间", "均衡", "高清", "原画（高码率）" },
            SelectedIndex = (int)initial.Quality, HorizontalAlignment = HorizontalAlignment.Stretch };
        var target = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["Hint"] };
        stack.Children.Add(quality);
        stack.Children.Add(target);
        var keep = new CheckBox { Content = "视频另存原始音轨（48 kHz WAV）", IsChecked = initial.KeepVideoAudio };
        stack.Children.Add(keep);
        int[] limits = [250, 500, 1000];
        var thresholds = new Grid();
        var skew = Field(thresholds, "音画偏差提醒阈值", ["250 ms", "500 ms", "1000 ms"], Array.IndexOf(limits, initial.SkewThresholdMs));
        stack.Children.Add(thresholds);
        var segmentation = Group("自动分段");
        int[] minutes = [0, 5, 15, 30, 60], sizes = [0, 100, 250, 500, 1000];
        var segmentTime = Field(segmentation, "按时长", ["关闭", "5 分钟", "15 分钟", "30 分钟", "60 分钟"], Array.IndexOf(minutes, initial.SegmentMinutes));
        var segmentSize = Field(segmentation, "按大小", ["关闭", "100 MiB", "250 MiB", "500 MiB", "1000 MiB"], Array.IndexOf(sizes, initial.SegmentMiB));
        stack.Children.Add(new TextBlock { Text = "同时设置时，以先到的限制为准。音频按原始 WAV 大小切分，视频大小为估算值。",
            Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap });
        void Refresh()
        {
            rate.IsEnabled = (AudioFormat)format.SelectedIndex != AudioFormat.Opus;
            if (!rate.IsEnabled) rate.SelectedIndex = Array.IndexOf(rates, 48000);
            Value = new()
            {
                Template = template.Text.Trim(), Audio = (AudioFormat)format.SelectedIndex, SplitChannels = split.IsOn,
                VoiceGain = (int)voiceGain.Value, MicGain = (int)micGain.Value,
                KeepVideoAudio = keep.IsChecked == true,
                SampleRate = rates[rate.SelectedIndex], Bitrate = bitrates[bitrate.SelectedIndex],
                SegmentMinutes = minutes[segmentTime.SelectedIndex], SegmentMiB = sizes[segmentSize.SelectedIndex],
                Video = (VideoFormat)container.SelectedIndex, FrameRate = frames[fps.SelectedIndex], Height = heights[resolution.SelectedIndex],
                Quality = (VideoQuality)quality.SelectedIndex, SkewThresholdMs = limits[skew.SelectedIndex]
            };
            target.Text = $"目标 {Value.VideoBitrate / 1000000d:F2} Mbps · 按所选分辨率编码，实际码率受编码器限制，原画档仍有损。";
            bitrate.IsEnabled = Value.Audio is AudioFormat.Mp3 or AudioFormat.M4a or AudioFormat.Opus;
            codecHint.Text = Value.Audio switch
            {
                AudioFormat.Flac => "FLAC 使用 Windows 无损编码。选择 48 kHz 可保留原始采样率。",
                AudioFormat.Opus => "Ogg Opus 固定为 48 kHz，使用内置编码和解码。",
                _ => ""
            };
            codecHint.Visibility = codecHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            IsPrimaryButtonEnabled = Value.Valid;
            preview.Foreground = DesktopWindow.Brush(Value.Valid ? "Subtle" : "Danger");
            preview.Text = Value.Valid ? Value.FileStem(DateTime.Now, "小林", false) + Value.Extension(false) : "请使用有效文件名和上方占位符";
        }
        template.TextChanged += (_, _) => Refresh();
        quality.SelectionChanged += (_, _) => Refresh();
        keep.Checked += (_, _) => Refresh();
        keep.Unchecked += (_, _) => Refresh();
        split.Toggled += (_, _) => Refresh();
        voiceGain.ValueChanged += (_, _) => Refresh();
        micGain.ValueChanged += (_, _) => Refresh();
        foreach (var field in new[] { format, rate, bitrate, container, fps, resolution, skew, segmentTime, segmentSize }) field.SelectionChanged += (_, _) => Refresh();
        Refresh();
    }

    private static ComboBox Field(Grid parent, string name, string[] choices, int selected)
    {
        var box = new ComboBox { Header = name, ItemsSource = choices, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(box, name);
        Grid.SetColumn(box, parent.ColumnDefinitions.Count);
        parent.ColumnDefinitions.Add(new());
        parent.Children.Add(box);
        return box;
    }
}
