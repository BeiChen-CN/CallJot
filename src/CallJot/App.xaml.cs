using Microsoft.UI.Xaml;
using CallJot.Audio;
using CallJot.Detection;
using CallJot.Recording;
using CallJot.Settings;
using CallJot.Shell;
using CallJot.Storage;

namespace CallJot;

public partial class App : Application
{
    private readonly CancellationTokenSource cancel = new();
    private Task detection = Task.CompletedTask;
    private readonly CallDetector detector = new();
    private TrayController? tray;
    private RecordingCoordinator coordinator = null!;
    private MainWindow window = null!;
    private EventWaitHandle? showRequest;
    private RegisteredWaitHandle? showListener;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            System.Windows.Forms.MessageBox.Show("当前系统不支持进程音频录制，请使用 Windows 11", "声笺 · CallJot");
            Exit();
            return;
        }
        bool trayOnly = Environment.GetCommandLineArgs().Skip(1).Contains(StartupRegistration.TrayArgument, StringComparer.OrdinalIgnoreCase);
        // Keep one window per installation, including manual launches after sign-in.
        var instancePath = System.Text.Encoding.UTF8.GetBytes(Environment.ProcessPath!.ToUpperInvariant());
        string instance = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(instancePath));
        showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CallJot.Show." + instance, out bool first);
        if (!first)
        {
            if (!trayOnly) showRequest.Set();
            showRequest.Dispose();
            Exit();
            return;
        }
        var migration = UserPaths.Migrate();
        var settings = AppSettings.Load(AppSettings.DefaultPath, out var warning);
        NetworkPolicy.Apply(settings.Offline);
        detector.Sources = settings.Sources;
        Appearance.Apply(settings.Appearance);
        bool legacy = File.Exists(Path.Combine(UserPaths.Data, "legacy-mode"));
        var store = new RecordingStore(legacy ? null : new LibraryDatabase(UserPaths.Data));
        coordinator = new(null, store, settings, detectionRules: detector.Rules);
        window = new(coordinator, store, detector);
        tray = new(window.ToggleTrayPanel, window.OpenFromTray, window.SetAutomatic, ExitRecorder);
        window.ExitForUpdate += ExitRecorder;
        window.HiddenToTray += tray.Hint;
        window.TrayChanged += tray.Update;
        var queue = window.DispatcherQueue;
        showListener = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
            queue.TryEnqueue(() => window.OpenFromTray(TrayTarget.Home)), null, Timeout.Infinite, false);
        if (!trayOnly) window.Activate();
        window.Initialize(warning ?? migration);
        detection = DetectAsync();
    }

    private async Task DetectAsync()
    {
        try { await detector.RunAsync(coordinator.ObserveAsync, cancel.Token); }
        catch (Exception e) { window.ShowError("通话检测已停止 · " + e.Message); }
    }

    private async void ExitRecorder()
    {
        if (cancel.IsCancellationRequested) return;
        showListener?.Unregister(null);
        cancel.Cancel();
        window.PrepareExit();
        await Task.WhenAll(Task.Run(coordinator.ShutdownAsync), detection, window.Transcription);
        tray?.Dispose();
        showRequest?.Dispose();
        window.Close();
        cancel.Dispose();
        Exit();
    }
}
