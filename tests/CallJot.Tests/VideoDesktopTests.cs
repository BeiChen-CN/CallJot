using CallJot.Recording;
using CallJot.Settings;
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

    private static async Task VerifyResizeAsync(VideoSession video, Form form)
    {
        using var first = await video.PreviewAsync();
        Assert.IsNotNull(first);
        Assert.AreEqual(320, first.PixelWidth);
        Assert.AreEqual(180, first.PixelHeight);
        form.BackColor = Color.Navy;
        form.ClientSize = new(450, 330);
        await Task.Delay(720);
        using var second = await video.PreviewAsync();
        Assert.IsNotNull(second);
        var pixels = new Windows.Storage.Streams.Buffer(320 * 180 * 4);
        second.CopyToBuffer(pixels);
        using var bytes = Windows.Storage.Streams.DataReader.FromBuffer(pixels);
        var data = new byte[pixels.Length];
        bytes.ReadBytes(data);
        int center = (90 * 320 + 160) * 4;
        Assert.IsGreaterThan((byte)80, data[center]);
        Assert.IsLessThan((byte)40, data[center + 1]);
        using var still = await video.PreviewAsync(true);
        Assert.IsNotNull(still);
        Assert.AreEqual(640, still.PixelWidth);
        Assert.AreEqual(360, still.PixelHeight);
        await video.StopAsync();
        Assert.IsNull(await video.PreviewAsync());
    }

    internal static async Task CaptureAsync(string path, int fps)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
                    await VerifyResizeAsync(video, form);
                    result.SetResult();
                }
                catch (Exception ex) { result.TrySetException(ex); }
                finally { form.Close(); }
            };
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(25));
        Assert.IsTrue(thread.Join(3000));
    }

    [TestMethod]
    public async Task ContinuousVideoCreatesPlayableCheckpointsAndPreservesAudioAfterPause()
    {
        var folder = Directory.CreateTempSubdirectory();
        string path = Path.Combine(folder.FullName, "movie.mp4");
        File.Create(path).Dispose();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var form = new Form { Text = "CallJot · 录屏分段测试", BackColor = Color.RoyalBlue };
            form.Shown += async (_, _) =>
            {
                try
                {
                    var options = new RecordingOptions { Height = 360, FrameRate = 15, KeepVideoAudio = true };
                    var hwnd = form.Handle;
                    await using var capture = new SegmentedSession(() => new VideoSession(hwnd, Environment.ProcessId, 640, 360, 15, new Tone())
                    { CheckpointInterval = TimeSpan.FromSeconds(1) }, options, true);
                    await capture.StartAsync(Environment.ProcessId, null, path, default);
                    await Task.Delay(1600);
                    await capture.PauseAsync();
                    if (capture.Durations.Count < 2) throw new InvalidDataException("没有生成中间分段");
                    await Task.Delay(250);
                    await capture.ResumeAsync();
                    await Task.Delay(750);
                    await capture.StopAsync();
                    completion.SetResult();
                }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally { form.Close(); }
            };
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var length = await MovieTools.ValidateAsync(path);
            Assert.IsGreaterThan(1.5, length.TotalSeconds);
            var clip = Path.Combine(folder.FullName, "trim.mp4");
            await Storage.ClipExport.SaveAsync(Storage.RecordingStore.Read(new FileInfo(path)), TimeSpan.FromMilliseconds(175),
                TimeSpan.FromMilliseconds(735), clip, default);
            Assert.AreEqual(.56, (await MovieTools.ValidateAsync(clip)).TotalSeconds, .2);
            var raw = SegmentedSession.ValidateAudio(Path.ChangeExtension(path, ".wav"));
            Assert.AreEqual(length.TotalSeconds, raw.TotalSeconds, .55);
            Assert.IsEmpty(CallJot.Recovery.RecoveryService.Scan(folder.FullName));
        }
        finally { if (thread.Join(2000)) folder.Delete(true); }
    }

    [TestMethod]
    [DataRow("mp4", 15)]
    [DataRow("wmv", 24)]
    public async Task WindowAndToneProduceDecodableMovie(string format, int fps)
    {
        var dir = Directory.CreateTempSubdirectory();
        string path = Path.Combine(dir.FullName, "test." + format);
        try
        {
            await CaptureAsync(path, fps);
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
        finally { dir.Delete(true); }
    }

    [TestMethod]
    [DataRow((int)VideoFormat.Mp4, 15)]
    [DataRow((int)VideoFormat.Wmv, 24)]
    public async Task JoinedMovieKeepsBothCapturedSegmentsAndExcludesPause(int format, int fps)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var options = new RecordingOptions { Video = (VideoFormat)format, Height = 360, FrameRate = fps };
            string PathFor(string stem) => Path.Combine(dir.FullName, stem + options.Extension(true));
            var first = PathFor("first");
            var second = PathFor("second");
            var output = PathFor("joined");
            await CaptureAsync(first, fps);
            var firstDuration = await MovieTools.ValidateAsync(first);
            await CaptureAsync(second, fps);
            var secondDuration = await MovieTools.ValidateAsync(second);
            File.Create(output).Dispose();
            await MovieTools.JoinAsync(new[] { first, second }, output, options, default);
            var duration = await MovieTools.ValidateAsync(output);
            Assert.AreEqual((firstDuration + secondDuration).TotalSeconds, duration.TotalSeconds, .25);
            var profile = await MediaEncodingProfile.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(output));
            Assert.AreEqual(640u, profile.Video.Width);
            Assert.AreEqual(360u, profile.Video.Height);
            Assert.AreEqual((double)fps, (double)profile.Video.FrameRate.Numerator / profile.Video.FrameRate.Denominator, .1);
            using var audio = new MediaFoundationReader(output);
            var data = new byte[16384];
            foreach (var at in new[] { firstDuration / 2, firstDuration + secondDuration / 2 })
            {
                audio.CurrentTime = at;
                audio.ReadExactly(data);
                Assert.IsTrue(data.Any(b => b != 0));
            }
        }
        finally { dir.Delete(true); }
    }
}
