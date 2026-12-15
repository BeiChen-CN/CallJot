using System.ComponentModel;
using System.Diagnostics;

namespace CallJot.Diagnostics;

internal sealed class ProcessTrend(int processors)
{
    private const int Capacity = 6;
    private readonly Queue<(double? Cpu, long? Bytes)> points = new(Capacity);
    private TimeSpan? lastCpu;
    private TimeSpan lastTime;

    internal void Sample()
    {
        TimeSpan? cpu = null;
        long? bytes = null;
        try { cpu = Environment.CpuUsage.TotalTime; }
        catch (Exception e) when (e is Win32Exception or NotSupportedException) { }
        try { bytes = Environment.WorkingSet; }
        catch (Exception e) when (e is Win32Exception or NotSupportedException) { }
        Add(Stopwatch.GetElapsedTime(0), cpu, bytes);
    }

    internal void Add(TimeSpan time, TimeSpan? cpu, long? bytes)
    {
        double? usage = null;
        if (lastCpu is TimeSpan previous && cpu is TimeSpan current && current >= previous && time > lastTime)
            usage = Math.Min(100, (current - previous) / (time - lastTime) * 100 / processors);
        lastTime = time;
        lastCpu = cpu;
        if (points.Count == Capacity) points.Dequeue();
        points.Enqueue((usage, bytes > 0 ? bytes : null));
    }

    internal string Describe()
    {
        string cpu = lastCpu == null ? "不支持查询" : points.Count == 1 ? "等待下次采样" :
            string.Join(" → ", points.Select(p => p.Cpu?.ToString("0.0") ?? "—"));
        string memory = points.Any(p => p.Bytes.HasValue)
            ? string.Join(" → ", points.Select(p => (p.Bytes / 1048576d)?.ToString("0.#") ?? "—")) : "不支持查询";
        return $"CPU (%)　{cpu}\n工作集 (MiB)　{memory}";
    }
}

// The UI and both export actions use the same frozen snapshot, even while monitoring is paused.
internal sealed class QualitySnapshot(ProcessTrend trend)
{
    internal string Capture { get; } = CaptureQuality.Describe();
    internal string Resources { get; } = trend.Describe();
    internal const string Explanation = "音频缺口按设备帧位置统计，静音也可能造成缺口，不能据此确认丢帧。重复帧指复用上一幅窗口画面。";
}
