using System.Threading.Channels;

namespace CallJot.Audio;

internal sealed class CaptionBuffer
{
    private readonly Channel<float[]> queue;
    private int dropped;
    internal int Dropped => Volatile.Read(ref dropped);
    internal CaptionBuffer() => queue = Channel.CreateBounded<float[]>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest }, _ => Interlocked.Increment(ref dropped));
    private float[] samples = new float[48000];
    private int count, frames;
    private float sum;
    internal IAsyncEnumerable<float[]> Read(CancellationToken token) => queue.Reader.ReadAllAsync(token);

    // The recorder provides stereo 48 kHz. Carry the partial decimation group across callbacks.
    internal void Push(ReadOnlySpan<float> stereo)
    {
        for (int i = 0; i + 1 < stereo.Length; i += 2)
        {
            sum += stereo[i] + stereo[i + 1];
            if (++frames < 3) continue;
            samples[count++] = sum / 6;
            frames = 0;
            sum = 0;
            if (count != samples.Length) continue;
            if (samples.AsSpan().ContainsAnyExcept(0f))
            {
                queue.Writer.TryWrite(samples);
                samples = new float[48000];
            }
            count = 0;
        }
    }
}
