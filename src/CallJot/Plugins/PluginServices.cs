using CallJot.Playback;
using CallJot.Settings;
using CallJot.Shell;
using CallJot.Storage;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Plugins;

internal sealed class PluginServices(Func<LibraryDatabase?>? library = null, Action? refresh = null,
    Action<RecordingFile, Guid?>? openTranscript = null, Action<RecordingFile, TimeSpan, TimeSpan>? exportClip = null, bool preview = false)
    : IPluginServices, ITranscriptHost, ITranscriptViewer, IClipHost
{
    internal static PluginServices Instance { get; } = new();
    public void ExportClip(RecordingFile file, TimeSpan start, TimeSpan end) => exportClip?.Invoke(file, start, end);
    public ITranscriptStore? Transcripts => library?.Invoke();
    public void RefreshLibrary() => refresh?.Invoke();
    public void OpenTranscript(RecordingFile file, Guid? versionId) => openTranscript?.Invoke(file, versionId);

    public string DataDirectory => preview ? Path.Combine(UserPaths.Data, "Preview") : UserPaths.Data;
    public bool AnimationsEnabled => Appearance.Animations;
    public event Action? AppearanceChanged
    {
        add => Appearance.Changed += value;
        remove => Appearance.Changed -= value;
    }

    public void CopySuccess(Button button) => Motion.CopySuccess(button);
    public IPlaybackHistory LoadHistory(RecordingFile file, TimeSpan duration) => PlaybackHistory.Load(file, duration);
    public Task SaveTextAsync(RecordingFile file, string transcript, string? summary) => file.Database is { } database
        ? Task.Run(() => database.SaveText(file.RecordingId, transcript, summary))
        : Task.CompletedTask;
}
