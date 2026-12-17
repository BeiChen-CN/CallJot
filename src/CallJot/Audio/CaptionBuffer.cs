using System.Threading.Channels;

namespace CallJot.Audio;

internal sealed class CaptionBuffer
{
    private const int Seconds = 3;
    private readonly Channel<(int Number, float[] Samples)> queue = Channel.CreateBounded<(int, float[])>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private float[] samples = new float[16000 * Seconds];
    private int count, frames, written, delivered, skipped;
    private float sum;

    internal async IAsyncEnumerable<float[]> Read([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in queue.Reader.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            skipped = item.Number - delivered - 1;
            delivered = item.Number;
            yield return item.Samples;
        }
    }

    // Format at the decoder, before UI dispatch. Both language updates describe the same input block.
    internal IProgress<string> WithGaps(IProgress<string> target) => new CaptionProgress(this, target);
    private sealed class CaptionProgress(CaptionBuffer owner, IProgress<string> target) : IProgress<string>
    {
        public void Report(string text) => target.Report(owner.skipped == 0 ? text : $"[跳过 {owner.skipped * Seconds} 秒] {text}");
    }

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
                queue.Writer.TryWrite((++written, samples));
                samples = new float[16000 * Seconds];
            }
            count = 0;
        }
    }
}
