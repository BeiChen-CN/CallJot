using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CallJot.Plugins;

public static class PluginApi
{
    public const int Version = 1;
    public const string AudioPlayback = "audio.playback";
    public const string VideoPlayback = "video.playback";
    public const string Transcription = "ai.transcription";
    public const string SignalAdapter = "call.signal";
    public const string TextProcessor = "transcript.process";
    public const string Notion = "notes.notion";
    public const string Feishu = "notes.feishu";

    public static bool Supports(int min, int max, string capability) => min > 0 && min <= Version && Version <= max &&
        capability is AudioPlayback or VideoPlayback or Transcription or SignalAdapter or TextProcessor or Notion or Feishu;
}

public interface IPlaybackHistory
{
    TimeSpan Resume { get; set; }
    IReadOnlyList<TimeSpan> Bookmarks { get; }
    bool Add(TimeSpan position);
    void Remove(TimeSpan position);
    void Save();
}

public interface IPluginServices
{
    string DataDirectory { get; }
    bool AnimationsEnabled { get; }
    event Action? AppearanceChanged;
    void CopySuccess(Button button);
    IPlaybackHistory LoadHistory(RecordingFile file, TimeSpan duration);
    Task SaveTextAsync(RecordingFile file, string transcript, string? summary);
}

public interface IPlayerPlugin
{
    event Action<bool>? VisibilityChanged;
    event Action<string>? Notify;
    FrameworkElement View { get; }
    void Open(RecordingFile file);
    void Pause();
    void Shutdown();
    void HandleKey(object sender, KeyRoutedEventArgs args);
    void SetCaptureActive(bool busy);
}

public interface IAiPlugin
{
    FrameworkElement View { get; }
    void Initialize(Window owner, ModelSettings settings, Func<ModelSettings, Task> save, Action<string> notify, Action openLibrary);
    void SetFiles(RecordingFile[] files);
    Task ConfigureAsync();
    Task TranscribeAsync(RecordingFile file);
    Task ShutdownAsync();
}
