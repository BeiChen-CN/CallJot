using CallJot.Playback;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace CallJot.Plugins;

internal sealed class AudioPlayerPlugin : IPlayerPlugin, ITimelinePlayer
{
    private readonly PlayerDock dock;

    public AudioPlayerPlugin(IPluginServices services) => dock = new(services);

    public FrameworkElement View => dock.View;
    public event Action<bool>? VisibilityChanged
    {
        add => dock.VisibilityChanged += value;
        remove => dock.VisibilityChanged -= value;
    }
    public event Action<string>? Notify
    {
        add => dock.Notify += value;
        remove => dock.Notify -= value;
    }

    public event Action<Guid, TimeSpan>? PositionChanged
    {
        add => dock.PositionChanged += value;
        remove => dock.PositionChanged -= value;
    }

    public void Open(RecordingFile file) => dock.Open(file);
    public void OpenAt(RecordingFile file, TimeSpan position) => dock.Open(file, position);
    public void Pause() => dock.Pause();
    public void Shutdown() => dock.Shutdown();
    public void HandleKey(object sender, KeyRoutedEventArgs args) => dock.HandleKey(sender, args);
    public void SetCaptureActive(bool busy) => dock.SetCaptureActive(busy);
}
