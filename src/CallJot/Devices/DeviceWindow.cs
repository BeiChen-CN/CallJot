using System.Diagnostics;
using CallJot.Settings;
using CallJot.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Devices;

internal sealed class DeviceWindow : Window
{
    private readonly AppSettings settings;
    private readonly Func<bool> busy;
    private readonly Button refresh = new() { Content = "重新检测" };
    private readonly Button start = new() { Content = "开始试录", Style = StyleOf("AccentButtonStyle") };
    private readonly Button stop = new() { Content = "停止" };
    private readonly Button replay = new() { Content = "试听" };
    private readonly Button delete = new() { Content = "删除" };
    private readonly TextBlock input = Text(), permission = Text(), process = Text(), storage = Text();
    private readonly TextBlock audio = Text(), video = Text(), status = Text();
    private readonly ProgressBar tone = new() { Maximum = 1 }, mic = new() { Maximum = 1 };
    private DeviceTrial? clip;
    private CancellationTokenSource? operation;
    private Task running = Task.CompletedTask;
    private bool checking, canTry, playing, discard, closing, closed;

    internal DeviceWindow(AppSettings settings, Func<bool> busy)
    {
        this.settings = settings;
        this.busy = busy;
        Title = "设备检测与试录 · 声笺";
        var header = new Grid();
        header.Children.Add(Text("设备检测", "PageHeading"));
        refresh.HorizontalAlignment = HorizontalAlignment.Right;
        header.Children.Add(refresh);
        var checks = new StackPanel { Spacing = 10 };
        Row(checks, "麦克风", input);
        Row(checks, "麦克风权限", permission);
        Row(checks, "进程音频", process);
        Row(checks, "音频编码", audio);
        Row(checks, "视频编码", video);
        Row(checks, "保存目录", storage);

        var trial = new StackPanel { Spacing = 12 };
        trial.Children.Add(Text("10 秒试录", "SectionHeading"));
        trial.Children.Add(Text("点击开始后，将播放提示音并录制本应用声音与麦克风。建议戴耳机，暂停其他播放。试录只保存在内存中，关闭窗口即删除。", "Hint"));
        Row(trial, "本应用声音", tone);
        Row(trial, "麦克风", mic);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in new[] { start, stop, replay, delete }) buttons.Children.Add(button);
        trial.Children.Add(buttons);
        trial.Children.Add(status);

        Content = new ScrollViewer
        {
            Background = DesktopWindow.Brush("PageBrush"),
            Content = new StackPanel
            {
                Padding = new(22), Spacing = 14,
                Children = { header, new Border { Style = StyleOf("Card"), Child = checks }, new Border { Style = StyleOf("Card"), Child = trial } }
            }
        };
        DesktopWindow.Center(this, 592, 650);
        DesktopWindow.SetMinimumSize(this, 484, 400);
        refresh.Click += async (_, _) => await InspectAsync();
        start.Click += (_, _) => Begin(false);
        replay.Click += (_, _) => Begin(true);
        stop.Click += (_, _) => Cancel(false);
        delete.Click += (_, _) =>
        {
            if (operation != null) Cancel(true);
            else
            {
                RemoveClip();
                Report("试录已删除");
                UpdateControls();
            }
        };
        AppWindow.Closing += async (_, args) =>
        {
            if (running.IsCompleted) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
            await StopTrialAsync();
            if (!closed) Close();
        };
        Closed += (_, _) =>
        {
            closed = true;
            if (operation == null) RemoveClip();
            else Cancel(true);
        };
        _ = InspectAsync();
    }

    private static Style StyleOf(string key) => (Style)Application.Current.Resources[key];
    private static TextBlock Text(string value = "", string? style = null)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
        if (style != null) text.Style = StyleOf(style);
        return text;
    }

    private static void Row(StackPanel parent, string label, FrameworkElement value)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new());
        grid.Children.Add(Text(label, "Hint"));
        Grid.SetColumn(value, 1);
        if (value is ProgressBar meter)
        {
            AutomationProperties.SetName(meter, label + "电平");
            meter.Foreground = DesktopWindow.Brush("Accent");
            meter.Background = DesktopWindow.Brush("MeterTrack");
            meter.VerticalAlignment = VerticalAlignment.Center;
        }
        grid.Children.Add(value);
        parent.Children.Add(grid);
    }

    private async Task InspectAsync()
    {
        checking = true;
        UpdateControls();
        Report("正在检测，未开启采集");
        var checks = await Task.Run(() => DeviceChecks.InspectAsync(settings));
        if (closed) return;
        static void Show(TextBlock field, DeviceCheck result)
        {
            field.Text = result.Text;
            field.Foreground = DesktopWindow.Brush(result.Available ? "TimerInk" : "Danger");
        }
        Show(input, checks.Input);
        Show(permission, checks.Permission);
        Show(process, checks.ProcessAudio);
        Show(storage, checks.Storage);
        Show(audio, checks.AudioEncoder);
        Show(video, checks.VideoEncoder);
        checking = false;
        canTry = checks.CanTry;
        Report(canTry ? "检测完成，未开启采集" : "请检查麦克风、权限和播放设备后重新检测", !canTry);
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool idle = operation == null && !checking;
        start.IsEnabled = idle && canTry && clip == null;
        refresh.IsEnabled = idle;
        replay.IsEnabled = idle && clip != null;
        stop.IsEnabled = operation is { IsCancellationRequested: false };
        delete.IsEnabled = !checking && clip != null && (idle || stop.IsEnabled);
        delete.Content = operation != null && clip != null && !playing ? "取消试录" : "删除";
    }

    private void Begin(bool playback)
    {
        if (closing || closed || operation != null) return;
        if (busy()) { Report("通话或录制进行中，请稍后再试", true); return; }
        playing = playback;
        discard = false;
        clip ??= new DeviceTrial();
        operation = new();
        UpdateControls();
        running = RunAsync(clip, operation);
    }

    private async Task RunAsync(DeviceTrial trial, CancellationTokenSource source)
    {
        Report(playing ? "正在试听" : "正在打开试录设备");
        var queue = DispatcherQueue;
        long started = 0;
        bool heardApp = false, heardMic = false;
        void Levels(float app, float voice) => queue.TryEnqueue(() =>
        {
            if (closed || operation != source || source.IsCancellationRequested) return;
            if (started == 0) started = Stopwatch.GetTimestamp();
            tone.Value = Math.Min(1, app);
            mic.Value = Math.Min(1, voice);
            heardApp |= app > 0;
            heardMic |= voice > 0;
            status.Text = $"正在试录 · {Math.Min(DeviceTrial.Seconds, 1 + (int)Stopwatch.GetElapsedTime(started).TotalSeconds)} / {DeviceTrial.Seconds} 秒";
        });
        try
        {
            if (playing) await Task.Run(() => trial.ReplayAsync(source.Token));
            else await Task.Run(() => trial.RecordAsync(settings.MicrophoneDeviceId, Levels, source.Token));
            if (discard) Report("试录已删除");
            else if (playing) Report(source.IsCancellationRequested ? "试听已停止" : "试听结束");
            else if (source.IsCancellationRequested) Report("试录已停止，可试听或删除");
            else if (!heardApp || !heardMic)
                Report(!heardApp && !heardMic ? "两路均未检测到声音" : !heardApp ? "未检测到本应用声音" : "未检测到麦克风声音", true);
            else Report("试录已保存到内存，可试听或删除");
        }
        catch (Exception error)
        {
            discard |= !playing;
            if (source.IsCancellationRequested) Report("试录已取消");
            else Report((playing ? "试听失败 · " : "试录失败 · ") + error.Message, true);
        }
        finally
        {
            if (discard) RemoveClip();
            source.Dispose();
            operation = null;
            if (!closed)
            {
                tone.Value = mic.Value = 0;
                UpdateControls();
            }
        }
    }

    private void Report(string message, bool error = false)
    {
        if (closed) return;
        status.Text = message;
        status.Foreground = DesktopWindow.Brush(error ? "Danger" : "Subtle");
    }

    private void RemoveClip()
    {
        clip?.Dispose();
        clip = null;
    }

    private void Cancel(bool remove)
    {
        discard |= remove;
        operation?.Cancel();
        if (!closed) UpdateControls();
    }

    internal Task StopTrialAsync()
    {
        if (operation != null) Cancel(true);
        return running;
    }
}
