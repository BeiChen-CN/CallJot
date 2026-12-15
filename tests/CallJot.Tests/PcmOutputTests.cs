using NAudio.Wave;
using CallJot.Audio;

namespace CallJot.Tests;

[TestClass]
public class PcmOutputTests
{
    [TestMethod]
    public void FullScaleSumsAreLimitedWithoutWrapping()
    {
        using var bytes = new MemoryStream();
        using (var output = new PcmOutput(bytes)) output.Write([2, -2, 3, -3, 1, -1], 6);
        using var reader = new WaveFileReader(new MemoryStream(bytes.ToArray()));
        var samples = new byte[12];
        Assert.AreEqual(12, reader.Read(samples, 0, 12));
        Assert.IsGreaterThan(32760, (int)BitConverter.ToInt16(samples));
        Assert.IsLessThan(-32760, (int)BitConverter.ToInt16(samples, 2));
        Assert.AreEqual(BitConverter.ToInt16(samples), BitConverter.ToInt16(samples, 4));
        Assert.AreEqual(BitConverter.ToInt16(samples, 2), BitConverter.ToInt16(samples, 6));
        Assert.AreEqual(16383, (int)BitConverter.ToInt16(samples, 8), 1);
    }

    [TestMethod]
    public void SeparateChannelsKeepIndependentLevelsAndClampOverloads()
    {
        using var bytes = new MemoryStream();
        using (var output = new PcmOutput(bytes, splitChannels: true)) output.Write([.5f, -.25f, 1.5f, -1.5f], 4);
        using var reader = new WaveFileReader(new MemoryStream(bytes.ToArray()));
        var samples = new byte[8];
        reader.ReadExactly(samples);
        Assert.AreEqual(16383, (int)BitConverter.ToInt16(samples), 1);
        Assert.AreEqual(-8192, (int)BitConverter.ToInt16(samples, 2), 1);
        Assert.AreEqual(32767, (int)BitConverter.ToInt16(samples, 4), 1);
        Assert.AreEqual(-32767, (int)BitConverter.ToInt16(samples, 6), 1);
    }

    private sealed class FullStream : MemoryStream
    {
        public bool Full;
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Full) throw new IOException("磁盘已满");
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Full) throw new IOException("磁盘已满");
            base.Write(buffer);
        }
    }

    [TestMethod]
    public void FailedWriteStillFinalizesPreviousFrames()
    {
        using var stream = new FullStream();
        using (var output = new PcmOutput(stream))
        {
            output.Write([1, 1], 2);
            stream.Full = true;
            Assert.ThrowsExactly<IOException>(() => output.Write([1, 1], 2));
            stream.Full = false;
        }
        using var reader = new WaveFileReader(new MemoryStream(stream.ToArray()));
        Assert.AreEqual(4L, reader.Length);
    }
}
