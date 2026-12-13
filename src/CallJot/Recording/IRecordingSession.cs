namespace CallJot.Recording;

internal interface IRecordingSession : IAsyncDisposable
{
    event Action<Exception>? Failed;
    event Action<float, float>? Levels;
    Task StartAsync(int rootProcessId, string? microphoneDeviceId, string outputPath, CancellationToken cancellationToken);
    Task StopAsync();
}
