using System.Runtime.InteropServices;
using Whisper.net.LibraryLoader;

namespace CallJot.Transcription;

internal sealed record InferenceHardware(long Memory, long Free, string Backend, bool Accelerated, InferenceHardware.Adapter[] Devices)
{
    internal sealed record Adapter(string Name, long Dedicated, long Shared);
    private const long GiB = 1L << 30;

    internal WhisperModel? Recommend(bool chinese, Func<WhisperModel, bool> installed)
    {
        long dedicated = Devices.Length == 0 ? 0 : Devices.Max(device => device.Dedicated);
        string[] preferences = Accelerated && dedicated >= 6 * GiB && Memory >= 8 * GiB
            ? ["large-v3-turbo", "small", "base", "tiny-q5_1"]
            : chinese && Memory >= 6 * GiB ? ["small", "base", "base-q5_1", "tiny-q5_1"]
            : Memory >= 3 * GiB ? ["base", "base-q5_1", "tiny-q5_1"] : ["tiny-q5_1"];
        foreach (string id in preferences)
        {
            var model = WhisperModel.All.First(m => m.Id == id);
            if (installed(model) || Free >= model.Bytes + 256 * 1024 * 1024) return model;
        }
        return null;
    }

    internal static InferenceHardware Read(string directory)
    {
        long free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        var backend = RuntimeOptions.LoadedLibrary;
        var memory = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        long available = GlobalMemoryStatusEx(ref memory) ? (long)memory.Available : 0;
        return new(available, free, backend?.ToString() ?? "未加载 · 按 CPU 估算",
            backend is RuntimeLibrary.Cuda or RuntimeLibrary.Cuda12 or RuntimeLibrary.Vulkan, EnumerateAdapters());
    }

    // DXGI 1.1 exposes dedicated and shared capacities separately, unlike Win32_VideoController.AdapterRAM.
    private static Adapter[] EnumerateAdapters()
    {
        Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
        if (CreateDXGIFactory1(ref iid, out var factory) < 0) return [];
        try
        {
            var list = new List<Adapter>();
            var seen = new HashSet<(uint, uint)>();
            var enumerate = Method<EnumAdapters1>(factory, 12);
            for (uint index = 0; enumerate(factory, index, out var adapter) == 0; index++)
            {
                try
                {
                    if (Method<GetDesc1>(adapter, 10)(adapter, out var info) == 0 && (info.Flags & 2) == 0 &&
                        seen.Add((info.LuidHigh, info.LuidLow)))
                        list.Add(new(info.Description, (long)info.Video, (long)info.Shared));
                }
                finally { Marshal.Release(adapter); }
            }
            return list.ToArray();
        }
        finally { Marshal.Release(factory); }
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
    private delegate int EnumAdapters1(nint factory, uint index, out nint adapter);
    private delegate int GetDesc1(nint adapter, out Description1 description);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Description1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Vendor, Device, Subsystem, Revision;
        public nuint Video, SystemMemory, Shared;
        public uint LuidLow, LuidHigh, Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong Total, Available, PageFile, AvailablePage, Virtual, AvailableVirtual, Extended;
    }
    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid iid, out nint factory);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
