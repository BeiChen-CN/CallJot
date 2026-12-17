using System.Security.Cryptography;
using CallJot.Plugins;

namespace CallJot.Transcription;

internal sealed record WhisperModel(string Id, string Name, long Bytes, string Sha256, string Hint)
{
    // Hugging Face ggerganov/whisper.cpp, LFS metadata at 5359861c739e955e79d9a303bcbc70fb988958b1.
    internal static readonly WhisperModel Base = new("base", "Base", 147951465,
        "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe", "默认模型，适合日常通话。");

    internal static IReadOnlyList<WhisperModel> All { get; } = new WhisperModel[]
    {
        new("tiny", "Tiny", 77691713, "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21", "速度优先，适合快速浏览录音。"),
        new("tiny-q5_1", "Tiny Q5", 32152673, "818710568da3ca15689e31a743197b520007872ff9576237bda97bd1b469c3d7", "体积最小的量化版，适合低配置设备。"),
        Base,
        new("base-q5_1", "Base Q5", 59707625, "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898", "Base 量化版，减少下载量和内存占用。"),
        new("small", "Small", 487601967, "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", "兼顾识别效果和转写速度。"),
        new("small-q5_1", "Small Q5", 190085487, "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb", "Small 量化版，适合内存有限的设备。"),
        new("medium", "Medium", 1533763059, "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208", "更注重识别效果，需要较多内存和处理时间。"),
        new("medium-q5_0", "Medium Q5", 539212467, "19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f", "Medium 量化版，减少下载量和内存占用。"),
        new("large-v3-turbo", "Large v3 Turbo", 1624555275, "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69", "加速版大模型，适合较长的录音。"),
        new("large-v3-turbo-q5_0", "Large v3 Turbo Q5", 574041195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2", "Turbo 量化版，减少下载量和内存占用。"),
        new("large-v3", "Large v3", 3095033483, "64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2", "优先考虑识别效果，内存占用高，CPU 转写较慢。"),
        new("large-v3-q5_0", "Large v3 Q5", 1081140203, "d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1", "Large v3 量化版，内存占用较低，CPU 转写较慢。")
    };

    // Whisper tokenizer order. Only v3 multilingual models include the Cantonese token.
    private static readonly IReadOnlyList<string> Languages = Array.AsReadOnly((
        "en zh de es ru ko fr ja pt tr pl ca nl ar sv it id hi fi vi he uk el ms cs ro da hu ta no th ur hr bg lt " +
        "la mi ml cy sk te fa lv bn sr az sl kn et mk br eu is hy ne mn bs kk sq sw gl mr pa si km sn yo so af oc " +
        "ka be tg sd gu am yi lo uz fo ht ps tk nn mt sa lb my bo tl mg as tt haw ln ha ba jw su").Split(' '));
    private static readonly IReadOnlyList<string> V3Languages = Array.AsReadOnly<string>([.. Languages, "yue"]);
    internal SpeechCapabilities Capabilities => new($"Whisper {Name}", Id.StartsWith("large-v3", StringComparison.Ordinal) ? V3Languages : Languages,
        TimingPrecision.Segment, SpeechFeatures.SplitChannels | SpeechFeatures.Cancellation | SpeechFeatures.Captions |
        (Id.StartsWith("large-v3-turbo", StringComparison.Ordinal) ? SpeechFeatures.None : SpeechFeatures.EnglishTranslation));

    internal string FileName => $"ggml-{Id}.bin";
    internal string Url(bool mirror) => $"https://{(mirror ? "hf-mirror.com" : "huggingface.co")}/ggerganov/whisper.cpp/resolve/main/{FileName}";
    internal string Size => FormatSize(Bytes);
    internal static string FormatSize(long bytes) => bytes >= 1L << 30 ? $"{bytes / 1073741824d:F2} GiB" : $"{bytes / 1048576d:F0} MiB";

    internal async Task<bool> VerifyAsync(string path, IProgress<long>? progress, CancellationToken token)
    {
        await using var file = Open(path);
        return file.Length == Bytes && await HashAsync(file, null, Bytes, progress, token) == Sha256;
    }

    internal async Task ImportAsync(string path, string destination, IProgress<long> progress, CancellationToken token)
    {
        if (Settings.NetworkPolicy.Offline && Settings.NetworkPolicy.IsNetworkPath(path)) throw new IOException("请选择本机模型文件");
        await using var stream = Open(path);
        if (stream.Length != Bytes) throw new InvalidDataException($"文件大小不符，请选择 {FileName}（{Size}）。");
        await InstallAsync(stream, destination, Sha256, progress, token, Bytes);
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
        81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal async Task DownloadAsync(string destination, bool mirror, IProgress<long> progress, CancellationToken token,
        HttpMessageHandler? transport = null)
    {
        using var access = Settings.NetworkPolicy.Begin(token);
        token = access.Token;
        using var client = transport == null ? new HttpClient() : new HttpClient(transport, false);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string partial = destination + ".partial", metadata = partial + ".etag";
        string url = Url(mirror);
        await using var lease = new FileStream(partial + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        long offset = 0;
        System.Net.Http.Headers.EntityTagHeaderValue? tag = null;
        if (File.Exists(partial) && File.Exists(metadata) && new FileInfo(metadata).Length < 4096 &&
            File.ReadAllLines(metadata) is [var origin, var previous] && origin == url &&
            System.Net.Http.Headers.EntityTagHeaderValue.TryParse(previous, out tag) && !tag.IsWeak && tag.Tag != "*")
            offset = new FileInfo(partial).Length;
        if (offset >= Bytes) offset = 0;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset > 0)
            {
                request.Headers.Range = new(offset, null);
                request.Headers.IfRange = new(tag!);
            }
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode == System.Net.HttpStatusCode.OK) offset = 0;
            else if (response.StatusCode == System.Net.HttpStatusCode.PartialContent || response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                if (offset == 0) throw new InvalidDataException("服务未返回完整模型，请更换来源。");
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent || range?.Unit != "bytes" || range.From != offset ||
                    range.To != Bytes - 1 || range.Length != Bytes || !tag!.Equals(response.Headers.ETag))
                {
                    offset = 0;
                    continue;
                }
            }
            else throw new HttpRequestException($"模型下载失败 · HTTP {(int)response.StatusCode}");
            if (response.Content.Headers.ContentLength is long length && length != Bytes - offset)
                throw new InvalidDataException("下载的模型大小不符，请更换来源后重试。");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await using (var output = new FileStream(partial, offset == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (offset == 0)
                {
                    File.Delete(metadata);
                    if (response.Headers.ETag is { IsWeak: false } current) File.WriteAllLines(metadata, [url, current.ToString()]);
                }
                long reported = offset;
                progress.Report(offset);
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, token)) > 0)
                {
                    if (output.Position + read > Bytes) throw new InvalidDataException("文件超出模型大小。");
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    if (output.Position - reported >= 1048576) progress.Report(reported = output.Position);
                }
                if (output.Position != Bytes) throw new InvalidDataException("下载中断，可再次下载以继续。");
            }
            if (!await VerifyAsync(partial, null, token))
            {
                File.Delete(partial);
                File.Delete(metadata);
                throw new InvalidDataException("模型校验失败，请重新下载。");
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, destination, true);
            File.Delete(metadata);
            return;
        }
    }

    internal static async Task InstallAsync(Stream source, string destination, string expectedHash,
        IProgress<long> progress, CancellationToken cancellationToken, long? expectedSize = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            string digest;
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                digest = await HashAsync(source, output, expectedSize, progress, cancellationToken);
            if (!digest.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("模型校验失败，请检查所选模型或重新下载。");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, destination, true);
        }
        finally { File.Delete(partial); }
    }

    private static async Task<string> HashAsync(Stream source, Stream? output, long? expectedSize,
        IProgress<long>? progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0, last = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, token)) > 0)
        {
            total += count;
            if (total > expectedSize) throw new InvalidDataException("文件超出模型大小，请检查来源。");
            hash.AppendData(buffer, 0, count);
            if (output != null) await output.WriteAsync(buffer.AsMemory(0, count), token);
            if (total - last >= 1024 * 1024) progress?.Report(last = total);
        }
        if (expectedSize.HasValue && total != expectedSize) throw new InvalidDataException("模型文件不完整，请重新下载或导入。");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
