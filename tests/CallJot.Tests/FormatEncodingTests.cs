using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CallJot.Audio;
using CallJot.Playback;
using CallJot.Plugins;
using CallJot.Recording;
using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;
using Concentus;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class FormatEncodingTests
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    [TestCleanup] public void Cleanup() => folder.Delete(true);

    private string Source(int frames)
    {
        string path = Path.Combine(folder.FullName, "原始.wav");
        using var writer = new WaveFileWriter(path, new WaveFormat(48000, 16, 2));
        var samples = new short[frames * 2];
        for (int i = 0; i < frames; i++)
            samples[2 * i + (i < frames / 2 ? 0 : 1)] = (short)(14500 * Math.Sin(2 * Math.PI * i * 440 / 48000));
        writer.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        return path;
    }

    [TestMethod]
    [DataRow("Flac", 44100, 44100)]
    [DataRow("Flac", 48000, 48000)]
    [DataRow("Opus", 44100, 48000)]
    public void SplitChannelsReachPlaybackAndTranscription(string format, int requestedRate, int expectedRate)
    {
        var options = new RecordingOptions { Audio = Enum.Parse<AudioFormat>(format), SplitChannels = true, SampleRate = requestedRate };
        var store = new RecordingStore();
        var path = store.Reserve(folder.FullName, options, "测试", false);
        string source = Source(48000);
        AudioExportSession.Encode(source, path, options);
        var recording = store.List(folder.FullName, new[] { source }).Single();
        Assert.IsTrue(recording.Playable);
        Assert.AreEqual(1000d, SegmentedSession.ValidateAudio(path).TotalMilliseconds, 50d);
        using var opus = format == "Opus" ? new OpusPlaybackStream(path) : null;
        using (WaveStream decoded = opus != null ? new WaveFileReader(opus) : new MediaFoundationReader(path))
        {
            Assert.AreEqual(expectedRate, decoded.WaveFormat.SampleRate);
            Assert.AreEqual(2, decoded.WaveFormat.Channels);
            if (format == "Flac" && requestedRate == 48000)
            {
                using var original = new WaveFileReader(source);
                var pcm = new byte[original.Length];
                original.ReadExactly(pcm);
                using var actual = new MemoryStream();
                decoded.CopyTo(actual);
                CollectionAssert.AreEqual(pcm, actual.ToArray());
            }
        }
        var right = new float[10];
        var left = WaveformReader.Read(path, 10, default, right);
        Assert.IsTrue(left[2] > .3f && right[2] < .05f && left[7] < .05f && right[7] > .3f);
        foreach (var channel in new[] { SpeechChannel.Remote, SpeechChannel.Microphone })
        {
            using var input = TranscriptionAudio.Open(path);
            var speech = TranscriptionAudio.SpeechSamples(input, channel);
            Assert.AreEqual(16000, speech.WaveFormat.SampleRate);
            var samples = new float[15000];
            int count = 0;
            while (count < samples.Length)
            {
                int n = speech.Read(samples.AsSpan(count));
                if (n == 0) break;
                count += n;
            }
            Assert.AreEqual(samples.Length, count);
            float early = samples[3000..5000].Max(), late = samples[11000..13000].Max();
            Assert.IsTrue(channel == SpeechChannel.Remote ? early > .3f && late < .05f : early < .05f && late > .3f);
        }
    }

    [TestMethod]
    public void ManagedOpusRejectsBadChecksumsAndSeeksWithoutShiftingFrames()
    {
        string source = Source(96001);
        string path = Path.ChangeExtension(source, ".opus");
        AudioExportSession.Encode(source, path, new() { Audio = AudioFormat.Opus });
        using (var wave = new OpusPlaybackStream(path))
        {
            Assert.AreEqual(44 + 96001 * 4, wave.Length);
            var bytes = new byte[wave.Length];
            wave.ReadExactly(bytes);
            wave.Seek(-4000, SeekOrigin.End);
            var tail = new byte[4000];
            wave.ReadExactly(tail);
            Assert.IsTrue(tail.Any(b => b != 0));
            wave.Position = 0;
            wave.ReadExactly(tail);
            CollectionAssert.AreEqual(bytes[..4000], tail);
        }
        byte[] damaged = File.ReadAllBytes(path);
        damaged[^1] ^= 1;
        File.WriteAllBytes(path, damaged);
        Assert.ThrowsExactly<InvalidDataException>(() => new OpusStream(path).Dispose());
        Assert.IsFalse(RecordingStore.Read(new FileInfo(path)).Playable);
    }

    [TestMethod]
    [DataRow(960, 96000)]
    [DataRow(47999, 192000)]
    public void OpusGranuleTrimsEncoderDelayWithoutLosingTheTail(int frames, int bitrate)
    {
        using var input = new WaveFileReader(Source(frames));
        using var output = new MemoryStream();
        new OggOpusWriter(output).Encode(input, bitrate);
        var data = output.GetBuffer().AsSpan(0, (int)output.Length);
        using var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
        var decoded = new short[(frames + 2 * 960) * 2];
        int skip = 0, sequence = 0, samples = 0;
        long last = 0;
        while (!data.IsEmpty)
        {
            Assert.IsTrue(data.StartsWith("OggS"u8));
            int header = 27 + data[26], size = 0;
            foreach (var segment in data[27..header]) size += segment;
            if (sequence++ == 0)
            {
                Assert.IsTrue(data[header..].StartsWith("OpusHead"u8));
                skip = BinaryPrimitives.ReadUInt16LittleEndian(data[(header + 10)..]);
                Assert.IsGreaterThan(0, skip);
            }
            else if (sequence > 2)
            {
                int start = header, length = 0;
                foreach (byte segment in data[27..header])
                {
                    length += segment;
                    if (segment == 255) continue;
                    samples += decoder.Decode(data.Slice(start, length), decoded.AsSpan(samples * 2), 960);
                    start += length;
                    length = 0;
                }
            }
            if (data.Length == header + size) Assert.AreEqual(4, data[5] & 4);
            last = BinaryPrimitives.ReadInt64LittleEndian(data[6..]);
            data = data[(header + size)..];
        }
        Assert.AreEqual((long)frames, last - skip);
        Assert.IsTrue(samples >= last && samples - last < 960);
        int tail = 0;
        for (int i = frames - 240; i < frames; i++)
            tail = Math.Max(tail, Math.Abs((int)decoded[(skip + i) * 2 + 1]));
        Assert.IsGreaterThan(5000, tail);
    }

    [TestMethod]
    [DataRow("Flac")]
    [DataRow("Opus")]
    public void IncompatibleSourceLeavesTheOriginalAndNoPartialRecording(string format)
    {
        var options = new RecordingOptions { Audio = Enum.Parse<AudioFormat>(format) };
        string source = Path.Combine(folder.FullName, "mono.wav");
        using (var mono = new WaveFileWriter(source, new WaveFormat(48000, 16, 1))) mono.Write(new byte[1024]);
        var original = File.ReadAllBytes(source);
        string path = new RecordingStore().Reserve(folder.FullName, options, "测试", false);
        Assert.ThrowsExactly<InvalidDataException>(() => AudioExportSession.Encode(source, path, options));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(source));
        Assert.AreEqual(0L, new FileInfo(path).Length);
    }

    [TestMethod]
    public void FlacReservesEnoughSpaceForIncompressiblePcmAndTheMerge()
    {
        var flac = new RecordingOptions { Audio = AudioFormat.Flac, Bitrate = 96 };
        Assert.IsGreaterThan(2L * 48000 * 4, DiskGuard.BytesPerSecond(flac, false));
    }
}
