using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace CallJot.Plugins;

internal interface IPlayerPlugin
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

internal interface IAiPlugin
{
    FrameworkElement View { get; }
    void Initialize(Window owner, ModelSettings settings, Func<ModelSettings, Task> save, Action<string> notify, Action openLibrary);
    void SetFiles(RecordingFile[] files);
    Task ConfigureAsync();
    Task TranscribeAsync(RecordingFile file);
    Task ShutdownAsync();
}
