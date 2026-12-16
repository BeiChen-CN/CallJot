using System.Runtime.InteropServices;
using CallJot.Settings;
using NAudio.MediaFoundation;
using Windows.Media.Editing;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace CallJot.Video;

internal static class MovieTools
{
    internal static async Task JoinAsync(IReadOnlyList<string> clips, string reservedOutputPath,
        RecordingOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (clips.Count < 2) throw new ArgumentException("合并视频至少需要两段录制");
        var extension = options.Extension(true);
        if (!Path.GetExtension(reservedOutputPath).Equals(extension, StringComparison.OrdinalIgnoreCase) ||
            clips.Any(path => !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("视频分段与保存格式不一致");

        var profile = LiveMovie.Profile(reservedOutputPath, options.Width, options.Height, options.FrameRate, options.Quality);
        var composition = new MediaComposition();
        foreach (var path in clips)
        {
            token.ThrowIfCancellationRequested();
            CheckContainer(path);
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(token);
            var clip = await MediaClip.CreateFromFileAsync(file).AsTask(token);
            if (clip.OriginalDuration <= TimeSpan.Zero || clip.EmbeddedAudioTracks.Count == 0 ||
                clip.GetVideoEncodingProperties() is not { Width: > 0, Height: > 0 })
                throw new InvalidDataException("视频分段缺少画面、声音或有效时长");
            composition.Clips.Add(clip);
        }

        var output = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(reservedOutputPath)).AsTask(token);
        if ((await output.GetBasicPropertiesAsync().AsTask(token)).Size != 0)
            throw new IOException("视频文件已存在");
        var failure = await composition.RenderToFileAsync(output, MediaTrimmingPreference.Precise, profile).AsTask(token);
        if (failure != TranscodeFailureReason.None)
            throw new IOException($"视频合并失败（{failure}）");
    }

    private static void CheckContainer(string path)
    {
        Span<byte> header = stackalloc byte[16];
        using var file = File.OpenRead(path);
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length)
            throw new InvalidDataException("视频文件头不完整");
        bool valid = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp4" => header[4..8].SequenceEqual("ftyp"u8),
            ".wmv" => new Guid(header) == new Guid("75B22630-668E-11CF-A6D9-00AA0062CE6C"), // ASF
            _ => throw new ArgumentException("视频仅支持 MP4 或 WMV")
        };
        if (!valid) throw new InvalidDataException("视频文件头与格式不符");
    }

    internal static Task<TimeSpan> ValidateAsync(string path) => ValidateAsync(path, default);

    internal static Task<TimeSpan> ValidateAsync(string path, CancellationToken token) => Task.Run(() =>
    {
        path = Path.GetFullPath(path);
        CheckContainer(path);
        MediaFoundationApi.Startup();
        try
        {
            var duration = Decode(path, FirstVideo, MediaTypes.MFMediaType_Video, Nv12, token);
            Decode(path, FirstAudio, MediaTypes.MFMediaType_Audio, AudioSubtypes.MFAudioFormat_PCM, token);
            return duration;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException or OverflowException)
        {
            throw new InvalidDataException($"视频解码失败（{ex.Message}）", ex);
        }
    }, token);

    private const int FirstVideo = -4, FirstAudio = -3, AllStreams = -2, MediaSource = -1;
    private static readonly Guid Nv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    // Select one stream per reader so the other stream cannot accumulate while decoding to EOF.
    private static unsafe TimeSpan Decode(string path, int stream, Guid major, Guid subtype, CancellationToken token)
    {
        Marshal.ThrowExceptionForHR(MFCreateSourceReaderFromURL(path, 0, out var reader));
        try
        {
            reader.SetStreamSelection(AllStreams, false);
            reader.SetStreamSelection(stream, true);
            Marshal.ThrowExceptionForHR(MFCreateMediaType(out var type));
            try
            {
                SetGuid(type, MediaFoundationAttributes.MF_MT_MAJOR_TYPE, major);
                SetGuid(type, MediaFoundationAttributes.MF_MT_SUBTYPE, subtype);
                reader.SetCurrentMediaType(stream, 0, type);
            }
            finally { Marshal.Release(type); }

            var key = MediaFoundationAttributes.MF_PD_DURATION;
            reader.GetPresentationAttribute(MediaSource, ref key, out var duration);
            if (duration.Type != (ushort)VarEnum.VT_UI8 || duration.Ticks <= 0)
                throw new InvalidDataException("视频时长无效");
            long? first = null;
            long last = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                reader.ReadSample(stream, 0, out _, out var flags, out long timestamp, out var sample);
                try
                {
                    if ((flags & SourceReaderFlags.Error) != 0) throw new InvalidDataException("音视频流解码失败");
                    if (sample != 0)
                    {
                        // IMFSample::GetTotalLength checks decoded data without copying the frame.
                        uint length;
                        var totalLength = (delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(nint**)sample)[45];
                        Marshal.ThrowExceptionForHR(totalLength(sample, &length));
                        if (length == 0) throw new InvalidDataException("音视频解码得到空帧");
                        first ??= timestamp;
                        last = timestamp;
                    }
                    if ((flags & SourceReaderFlags.EndOfStream) != 0) break;
                }
                finally { if (sample != 0) Marshal.Release(sample); }
            }
            // Timestamps mark sample starts. Allow a final frame and codec padding (notably WMA).
            if (first == null || Math.Abs(checked(last - first.Value - duration.Ticks)) > TimeSpan.TicksPerSecond / 4)
                throw new InvalidDataException(stream == FirstVideo ? "画面缺失或时长异常" : "声音缺失或时长异常");
            return TimeSpan.FromTicks(duration.Ticks);
        }
        finally { Marshal.ReleaseComObject(reader); }
    }

    private static unsafe void SetGuid(nint type, Guid key, Guid value)
    {
        // IMFMediaType inherits IMFAttributes::SetGUID.
        var set = (delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)(*(nint**)type)[24];
        Marshal.ThrowExceptionForHR(set(type, &key, &value));
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public long Ticks;
    }

    [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        void GetStreamSelection(int stream, out bool selected);
        void SetStreamSelection(int stream, bool selected);
        void GetNativeMediaType(int stream, int index, out nint type);
        void GetCurrentMediaType(int stream, out nint type);
        void SetCurrentMediaType(int stream, nint reserved, nint type);
        void SetCurrentPosition(ref Guid format, ref PropVariant position);
        void ReadSample(int stream, int control, out int actual, out SourceReaderFlags flags, out long timestamp, out nint sample);
        void Flush(int stream);
        void GetServiceForStream(int stream, ref Guid service, ref Guid iid, out nint result);
        void GetPresentationAttribute(int stream, ref Guid key, out PropVariant value);
    }

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string path, nint attributes, out IMFSourceReader reader);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out nint type);
}
