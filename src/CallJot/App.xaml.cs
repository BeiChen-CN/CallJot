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
        if (Environment.GetCommandLineArgs() is [_, "--validate-upgrade"])
        {
            ValidateUpgrade();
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
        if (settings.RequireHello)
        {
            try { AppSettings.EnsureHelloMarker(AppSettings.DefaultPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warning = "无法保存 Windows Hello 锁定标记 · " + e.Message; }
        }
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
        window.TranscriptReady += tray.Transcribed;
        coordinator.RecordingFinished += (saved, english) => queue.TryEnqueue(() =>
        {
            if (!cancel.IsCancellationRequested) tray.Finished(saved, english);
        });
        showListener = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
            queue.TryEnqueue(() => window.OpenFromTray(TrayTarget.Home)), null, Timeout.Infinite, false);
        window.Initialize(warning ?? migration);
        if (!trayOnly) window.Activate();
        detection = DetectAsync();
    }

    private void ValidateUpgrade()
    {
        var payload = new DirectoryInfo(AppContext.BaseDirectory);
        if (payload.Name != "files" || payload.Parent is not { } stage || !stage.Name.StartsWith(".update-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(stage.Name[8..], "N", out _)) { Exit(); return; }
        var probe = Path.Combine(stage.FullName, "probe");
        if (!Directory.Exists(probe)) { Exit(); return; }
        try
        {
            NetworkPolicy.Apply(true);
            var settings = AppSettings.Load(Path.Combine(probe, "settings.json"), out var warning);
            if (warning != null) return;
            Appearance.Apply(settings.Appearance);
            var database = new LibraryDatabase(probe);
            database.Query();
            var store = new RecordingStore(database);
            window = new MainWindow(new(null, store, settings), store, detector);
            File.WriteAllText(Path.Combine(probe, "ready"), Plugins.Updates.Current.ToString());
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // No readiness receipt means the updater must retain the previous build.
            Environment.ExitCode = 1;
        }
        finally { Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(Exit); }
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
