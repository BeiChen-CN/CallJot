using CallJot.Video;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class MovieToolsTests
{
    [TestMethod]
    [DataRow(".mp4")]
    [DataRow(".wmv")]
    public async Task HeaderWithoutDecodableStreamsIsRejected(string extension)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "broken" + extension);
            var header = extension == ".mp4" ? Convert.FromHexString("000000106674797069736f6d00000000")
                : new Guid("75B22630-668E-11CF-A6D9-00AA0062CE6C").ToByteArray();
            File.Create(path).Dispose();
            await Assert.ThrowsAsync<InvalidDataException>(() => MovieTools.ValidateAsync(path));
            File.WriteAllBytes(path, header);
            await Assert.ThrowsAsync<InvalidDataException>(() => MovieTools.ValidateAsync(path));
            CollectionAssert.AreEqual(header, File.ReadAllBytes(path));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task DecodableAudioWithoutVideoIsRejected()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "audio.mp4");
            using var pcm = new RawSourceWaveStream(new MemoryStream(new byte[192000]), new WaveFormat(48000, 16, 2));
            MediaFoundationEncoder.EncodeToAac(pcm, path, 128000);
            using (var reader = new MediaFoundationReader(path)) Assert.IsGreaterThan(0, reader.Read(new byte[4096], 0, 4096));
            await Assert.ThrowsAsync<InvalidDataException>(() => MovieTools.ValidateAsync(path));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task MixedFormatsAndCancellationLeaveReservationEmpty()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var output = Path.Combine(dir.FullName, "joined.mp4");
            File.Create(output).Dispose();
            await Assert.ThrowsAsync<ArgumentException>(() => MovieTools.JoinAsync(new[] { "a.mp4", "b.wmv" }, output, new(), default));
            await Assert.ThrowsAsync<OperationCanceledException>(() => MovieTools.JoinAsync(new[] { "a.mp4", "b.mp4" }, output, new(), new(true)));
            Assert.AreEqual(0L, new FileInfo(output).Length);
        }
        finally { dir.Delete(true); }
    }
}
