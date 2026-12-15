using CallJot.Recording;
using CallJot.Video;
using NAudio.Wave;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace CallJot.Tests;

[TestClass]
[TestCategory("InteractiveDesktop")]
public class VideoDesktopTests
{
    private sealed class Tone : IRecordingSession
    {
        public event Action<Exception>? Failed;
        public event Action<float, float>? Levels;
        private readonly CancellationTokenSource cancel = new();
        private Task? pump;
        public Task StartAsync(int pid, string? mic, string path, CancellationToken token)
        {
            pump = Task.Run(async () =>
            {
                try
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                    using var writer = new WaveFileWriter(file, new WaveFormat(48000, 16, 2));
                    var data = Enumerable.Range(0, 1920).Select(n => (float)Math.Sin(n * .1) * .18f).ToArray();
                    while (!cancel.IsCancellationRequested)
                    {
                        writer.WriteSamples(data, 0, data.Length);
                        Levels?.Invoke(.18f, .18f);
                        await Task.Delay(20);
                    }
                }
                catch (Exception ex) { Failed?.Invoke(ex); throw; }
            });
            return Task.CompletedTask;
        }
        public async Task StopAsync() { cancel.Cancel(); if (pump != null) await pump; }
        public ValueTask DisposeAsync() { cancel.Dispose(); return ValueTask.CompletedTask; }
    }

    [TestMethod]
    [DataRow("mp4", 15)]
    [DataRow("wmv", 24)]
    public async Task WindowAndToneProduceDecodableMovie(string format, int fps)
    {
        var dir = Directory.CreateTempSubdirectory();
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string path = Path.Combine(dir.FullName, "test." + format);
        File.Create(path).Dispose();
        var thread = new Thread(() =>
        {
            using var form = new Form { Text = "CallJot · 视频录制测试", BackColor = Color.Teal, ClientSize = new(520, 300) };
            form.Shown += async (_, _) =>
            {
                try
                {
                    await using var video = new VideoSession(form.Handle, Environment.ProcessId, 640, 360, fps, new Tone());
                    await video.StartAsync(Environment.ProcessId, null, path, default);
                    await Task.Delay(550);
                    form.BackColor = Color.Navy;
                    form.ClientSize = new(450, 330);
                    await Task.Delay(720);
                    await video.StopAsync();
                    result.SetResult();
                }
                catch (Exception ex) { result.TrySetException(ex); }
                finally { form.Close(); }
            };
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            await result.Task.WaitAsync(TimeSpan.FromSeconds(25));
            var profile = await MediaEncodingProfile.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(path));
            Assert.IsNotNull(profile.Video);
            Assert.IsNotNull(profile.Audio);
            Assert.AreEqual(640u, profile.Video.Width);
            Assert.AreEqual(360u, profile.Video.Height);
            Assert.AreEqual((double)fps, (double)profile.Video.FrameRate.Numerator / profile.Video.FrameRate.Denominator, .1);
            using var audio = new MediaFoundationReader(path);
            Assert.IsGreaterThan(.5, audio.TotalTime.TotalSeconds);
            var data = new byte[16384];
            audio.ReadExactly(data);
            Assert.IsTrue(data.Any(b => b != 0));
        }
        finally { if (thread.Join(1000)) dir.Delete(true); }
    }
}
