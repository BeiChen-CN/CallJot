using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using CallJot.Detection;
using CallJot.Shell;
using Windows.ApplicationModel.DataTransfer;

namespace CallJot.Diagnostics;

public sealed partial class CallDiagnostics : Window
{
    private readonly DiagnosticReport report;
    private readonly DetectionRules rules;
    private readonly CancellationTokenSource closing = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Channel<DetectorSample> samples = Channel.CreateBounded<DetectorSample>(new BoundedChannelOptions(40)
    {
        SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private long lastUpdate = Environment.TickCount64;
    private bool paused, refreshing, stalled;
    private string? inspection;

    internal CallDiagnostics(WeixinCallDetector detector)
    {
        InitializeComponent();
        rules = detector.Rules;
        report = new(rules);
        RuleStatus.Text = report.RuleStatus;
        DesktopWindow.Center(this, 820, 680);
        DesktopWindow.SetMinimumSize(this, 620, 430);
        AutomationProperties.SetName(PauseMonitor, PauseLabel.Text);
        Advice.Text = report.Advice;
        timer.Tick += Tick;
        detector.Sampled += Receive;
        Closed += (_, _) =>
        {
            detector.Sampled -= Receive;
            timer.Stop();
            timer.Tick -= Tick;
            closing.Cancel();
            closing.Dispose();
        };
        timer.Start();
    }

    // The detector thread never calls WinUI, waits for a dispatcher or formats reports.
    private void Receive(DetectorSample sample) => samples.Writer.TryWrite(sample);

    private void Tick(object? sender, object e)
    {
        bool received = false, changed = false;
        while (samples.Reader.TryRead(out var sample))
        {
            received = true;
            changed |= report.Record(sample);
        }
        if (!received)
        {
            if (stalled || Environment.TickCount64 - lastUpdate < 5000) return;
            stalled = true;
            FinishRefresh();
            MonitorState.Text = paused ? "刷新超时 · 已暂停" : "采样未更新";
            Advice.Text = "超过 5 秒未收到新采样，当前结果可能已过期。请检查主窗口的检测提示。";
            return;
        }
        lastUpdate = Environment.TickCount64;
        if (refreshing || stalled)
        {
            stalled = false;
            FinishRefresh();
            Advice.Text = report.Advice;
        }
        SampleTime.Text = $"上次更新 {report.Current!.Time:HH:mm:ss.fff}";
        if (!changed) return;
        Summary.Text = report.Summary;
        Advice.Text = report.Advice;
        ColumnLabels.Visibility = report.Rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RootRows.ItemsSource = report.Rows;
        ChangeLog.Text = report.History;
        CopyReport.IsEnabled = true;
    }

    private void FinishRefresh()
    {
        refreshing = false;
        RefreshSample.IsEnabled = true;
        MonitorState.Text = paused ? "监测已暂停" : "实时监测";
        if (paused) timer.Stop();
    }

    private void ToggleMonitor(object sender, RoutedEventArgs e)
    {
        paused = !paused;
        PauseLabel.Text = paused ? "继续监测" : "暂停监测";
        AutomationProperties.SetName(PauseMonitor, PauseLabel.Text);
        PauseIcon.Glyph = paused ? "\uE768" : "\uE769";
        if (paused) FinishRefresh();
        else Refresh(sender, e);
    }

    private void Refresh(object sender, RoutedEventArgs e)
    {
        // Pausing freezes both the visible snapshot and the change log. Skip the paused interval.
        if (paused || !timer.IsEnabled)
            while (samples.Reader.TryRead(out _)) { }
        refreshing = true;
        stalled = false;
        lastUpdate = Environment.TickCount64;
        MonitorState.Text = "正在刷新";
        RefreshSample.IsEnabled = false;
        timer.Start();
    }

    private async void Inspect(object sender, RoutedEventArgs e)
    {
        InspectWindows.IsEnabled = false;
        Inspecting.IsActive = true;
        var token = closing.Token;
        try
        {
            var value = await Task.Run(() => WindowInspection.Capture(token, rules), token).WaitAsync(token);
            if (token.IsCancellationRequested) return;
            inspection = value;
            Structure.Text = value;
            Structure.Visibility = Visibility.Visible;
            Structure.StartBringIntoView();
            InspectionHint.Text = $"读取完成 {DateTime.Now:HH:mm:ss} · 结构快照独立于实时采样";
            InspectWindows.Content = "刷新结构";
            CopyReport.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                Inspecting.IsActive = false;
                InspectWindows.IsEnabled = true;
            }
        }
    }

    private void Copy(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(report.Format(inspection));
            Clipboard.SetContent(data);
            Motion.CopySuccess(CopyReport);
            Notice.Text = "已复制 · 含进程编号和采样时间";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            Notice.Text = "无法访问剪贴板，请稍后重试。";
        }
    }
}
