using System.Runtime.InteropServices;

namespace CallJot.Transcription;

internal static class CudaMemory
{
    // NVML and CUDA can enumerate multiple GPUs in different orders. Only attribute a single adapter.
    internal static long? Available()
    {
        try
        {
            if (nvmlInit_v2() != 0) return null;
            try
            {
                if (nvmlDeviceGetCount_v2(out uint count) != 0 || count != 1 ||
                    nvmlDeviceGetHandleByIndex_v2(0, out var device) != 0 || nvmlDeviceGetMemoryInfo(device, out var memory) != 0)
                    return null;
                return memory.Free;
            }
            finally { nvmlShutdown(); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return null; }
    }

    internal static string? Check(long? free, long modelBytes, int reserveMiB)
    {
        if (free == null) return reserveMiB == 0 ? null : "无法确认 CUDA 可用显存，已按预留设置使用 CPU。";
        long reserve = (long)reserveMiB << 20;
        // File size is a lower bound estimate. Native buffers and concurrent workloads may require more.
        return free.Value - reserve < modelBytes
            ? $"CUDA 可用显存 {WhisperModel.FormatSize(free.Value)}，预留 {reserveMiB} MiB 后不足以加载模型，已改用 CPU。"
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory { public long Total, Free, Used; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true)] private static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true)] private static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true)] private static extern int nvmlDeviceGetMemoryInfo(nint device, out Memory memory);
}
