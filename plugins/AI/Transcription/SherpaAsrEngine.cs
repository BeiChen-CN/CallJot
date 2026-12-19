using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Transcription;

internal sealed record SherpaAsrModel(string Id, string Name, string ModelFlag, IReadOnlyList<string> Languages,
    TimingPrecision Timing, string License, string SourceUrl, string Note)
{
    internal static readonly SherpaAsrModel SenseVoiceSmall = new(
        "sense-voice-small", "SenseVoiceSmall", "--sense-voice-model",
        Array.AsReadOnly(["zh", "yue", "en", "ja", "ko"]), TimingPrecision.Segment,
        "FunASR MODEL_LICENSE（须保留来源、作者与模型名称）",
        "https://huggingface.co/FunAudioLLM/SenseVoiceSmall",
        "支持中文、粤语、英语、日语、韩语，输出词元级时码。需另行导入 ONNX 权重与 sherpa-onnx 运行库。");

    internal static readonly SherpaAsrModel ParaformerChuan = new(
        "paraformer-large-chuan", "Paraformer (WSChuan)", "--paraformer",
        Array.AsReadOnly(["zh"]), TimingPrecision.Chunk,
        "Apache-2.0",
        "https://huggingface.co/ASLP-lab/WSChuan-ASR",
        "中文/川话微调模型，无词元级时码，时间表示识别片段范围。需另行导入 ONNX 权重与 sherpa-onnx 运行库。");

    internal static IReadOnlyList<SherpaAsrModel> All { get; } = Array.AsReadOnly([SenseVoiceSmall, ParaformerChuan]);

    internal SpeechCapabilities Capabilities => new(
        Name, Languages, Timing, SpeechFeatures.SplitChannels | SpeechFeatures.Cancellation);
}

internal sealed partial class SherpaAsrEngine(string dataDirectory)
{
    private const string RuntimeExe = "sherpa-onnx-offline.exe";
    private const string ManifestName = "manifest.sha256";
    private readonly string selectionFile = Path.Combine(dataDirectory, "asr-engine.txt");
    private readonly string runtimeRoot = Path.Combine(dataDirectory, "Inference", "sherpa-onnx");
    private readonly string modelsRoot = Path.Combine(dataDirectory, "Models", "sherpa");

    internal string RuntimeFolder => runtimeRoot;
    internal string ModelFolder(SherpaAsrModel model) => Path.Combine(modelsRoot, model.Id);

    internal SherpaAsrModel? Active
    {
        get
        {
            try
            {
                if (!File.Exists(selectionFile)) return null;
                var id = File.ReadAllText(selectionFile).Trim();
                return SherpaAsrModel.All.FirstOrDefault(m => m.Id == id);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    internal void Select(SherpaAsrModel? model)
    {
        Directory.CreateDirectory(dataDirectory);
        if (model == null)
        {
            if (File.Exists(selectionFile)) File.Delete(selectionFile);
        }
        else File.WriteAllText(selectionFile, model.Id, Encoding.UTF8);
    }

    internal bool RuntimeInstalled => File.Exists(Path.Combine(runtimeRoot, RuntimeExe)) &&
        File.Exists(Path.Combine(runtimeRoot, ManifestName));

    internal bool ModelInstalled(SherpaAsrModel model) =>
        File.Exists(Path.Combine(ModelFolder(model), ManifestName)) &&
        File.Exists(Path.Combine(ModelFolder(model), "tokens.txt")) &&
        (File.Exists(Path.Combine(ModelFolder(model), "model.int8.onnx")) ||
         File.Exists(Path.Combine(ModelFolder(model), "model.onnx")));

    internal SpeechCapabilities? Negotiate(SpeechFeatures required)
    {
        var active = Active;
        if (active == null || !RuntimeInstalled || !ModelInstalled(active)) return null;
        return active.Capabilities.Supports(required) ? active.Capabilities : null;
    }

    internal void ImportRuntime(string sourceDirectory, CancellationToken token = default)
    {
        NetworkPolicy.RequireLocal(sourceDirectory);
        if (!Directory.Exists(sourceDirectory)) throw new DirectoryNotFoundException("找不到 sherpa-onnx 运行目录。");
        string exeSource = Path.Combine(sourceDirectory, RuntimeExe);
        if (!File.Exists(exeSource)) throw new FileNotFoundException($"所选目录缺少 {RuntimeExe}。");
        var files = Directory.EnumerateFiles(sourceDirectory)
            .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".exe" or ".dll")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        CopyVerified(files, runtimeRoot, token);
    }

    internal void ImportModel(SherpaAsrModel model, string sourceDirectory, CancellationToken token = default)
    {
        NetworkPolicy.RequireLocal(sourceDirectory);
        if (!Directory.Exists(sourceDirectory)) throw new DirectoryNotFoundException("找不到模型目录。");
        string tokens = Path.Combine(sourceDirectory, "tokens.txt");
        if (!File.Exists(tokens)) throw new FileNotFoundException("模型目录缺少 tokens.txt。");
        string int8 = Path.Combine(sourceDirectory, "model.int8.onnx");
        string fp32 = Path.Combine(sourceDirectory, "model.onnx");
        string weights = File.Exists(int8) ? int8 : File.Exists(fp32) ? fp32
            : throw new FileNotFoundException("模型目录缺少 model.int8.onnx 或 model.onnx。");
        CopyVerified([weights, tokens], ModelFolder(model), token);
    }

    internal void RemoveModel(SherpaAsrModel model)
    {
        var folder = ModelFolder(model);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        if (Active?.Id == model.Id) Select(null);
    }

    internal void RemoveRuntime()
    {
        if (Directory.Exists(runtimeRoot)) Directory.Delete(runtimeRoot, true);
    }

    internal (string ExePath, string ModelPath, string TokensPath) VerifyPaths(SherpaAsrModel model, CancellationToken token = default)
    {
        VerifyManifest(runtimeRoot, [RuntimeExe], token);
        var modelDir = ModelFolder(model);
        var manifest = VerifyManifest(modelDir, ["tokens.txt"], token);
        var weightsName = manifest.Contains("model.int8.onnx") ? "model.int8.onnx"
            : manifest.Contains("model.onnx") ? "model.onnx"
            : throw new InvalidDataException($"模型 {model.Name} 缺少已校验的 ONNX 权重。");
        return (Path.Combine(runtimeRoot, RuntimeExe), Path.Combine(modelDir, weightsName), Path.Combine(modelDir, "tokens.txt"));
    }

    private static void CopyVerified(string[] sources, string destination, CancellationToken token)
    {
        var staging = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            var lines = new List<string>(sources.Length);
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(source);
                string target = Path.Combine(staging, name);
                using var input = File.OpenRead(source);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var output = File.Create(target))
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        sha.AppendData(buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                }
                lines.Add($"{Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()}  {name}");
            }
            File.WriteAllLines(Path.Combine(staging, ManifestName), lines, Encoding.ASCII);
            if (Directory.Exists(destination)) Directory.Delete(destination, true);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    private static HashSet<string> VerifyManifest(string folder, string[] required, CancellationToken token)
    {
        string manifestPath = Path.Combine(folder, ManifestName);
        if (!File.Exists(manifestPath)) throw new InvalidDataException("缺少校验清单，请重新导入。");
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadAllLines(manifestPath))
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var parts = raw.Split("  ", 2);
            if (parts.Length != 2 || parts[0].Length != 64 || Path.GetFileName(parts[1]) != parts[1])
                throw new InvalidDataException("校验清单格式无效，请重新导入。");
            string filePath = Path.Combine(folder, parts[1]);
            if (!File.Exists(filePath)) throw new FileNotFoundException($"缺少文件：{parts[1]}，请重新导入。");
            using var stream = File.OpenRead(filePath);
            string digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!digest.Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"文件校验失败：{parts[1]}，请重新导入。");
            verified.Add(parts[1]);
        }
        foreach (var need in required)
            if (!verified.Contains(need)) throw new InvalidDataException($"校验清单缺少必要文件：{need}。");
        return verified;
    }

    internal async Task<TranscriptLine[]> TranscribeTimelineAsync(string path, bool split,
        IProgress<int> progress, CancellationToken token, ChunkSession? checkpoints = null)
    {
        var model = Active ?? throw new InvalidOperationException("未选择中文识别引擎。");
        var (exePath, modelPath, tokensPath) = VerifyPaths(model, token);
        NetworkPolicy.RequireLocal(path);
        var channels = split ? [SpeechChannel.Remote, SpeechChannel.Microphone] : new[] { SpeechChannel.Mixed };
        var result = new List<TranscriptLine>();
        using var audio = TranscriptionAudio.Open(path);
        long totalMs = Math.Max(1, (long)audio.TotalTime.TotalMilliseconds);
        int threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        int index = 0;
        foreach (var channel in channels)
        {
            token.ThrowIfCancellationRequested();
            if (checkpoints?.Completed.TryGetValue(index, out var cached) == true)
            {
                result.AddRange(cached);
                index++;
                progress.Report(Math.Min(99, index * 100 / channels.Length));
                continue;
            }
            if (checkpoints != null) await checkpoints.Control.WaitAsync(token);
            audio.Position = 0;
            var samples = TranscriptionAudio.SpeechSamples(audio, channel,
                checkpoints?.Normalize == true, checkpoints?.Denoise == true);
            var list = new List<float>(Math.Min(16000 * 60 * 5, (int)Math.Min(int.MaxValue / 4, totalMs * 16)));
            float[] buffer = new float[16000];
            int read;
            while ((read = samples.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < read; i++) list.Add(buffer[i]);
            }
            var processed = list.ToArray();
            var tempWav = Path.Combine(Path.GetTempPath(), $"calljot-sherpa-{Guid.NewGuid():N}.wav");
            try
            {
                WritePcm16MonoWav(processed, tempWav);
                var raw = await RunOfflineCliAsync(exePath, model, modelPath, tokensPath, tempWav, threads, token);
                var parsed = ParseOutput(raw, channel, 0, totalMs, model);
                result.AddRange(parsed);
                checkpoints?.Save(index, parsed);
            }
            finally { if (File.Exists(tempWav)) File.Delete(tempWav); }
            index++;
            progress.Report(Math.Min(99, index * 100 / channels.Length));
        }
        progress.Report(100);
        return result.OrderBy(l => l.StartMs).ThenBy(l => l.Channel).ToArray();
    }

    internal async Task<string> RecognizeIntervalAsync(string path, TranscriptLine line, CancellationToken token)
    {
        var model = Active ?? throw new InvalidOperationException("未选择中文识别引擎。");
        var (exePath, modelPath, tokensPath) = VerifyPaths(model, token);
        NetworkPolicy.RequireLocal(path);
        long span = line.EndMs - line.StartMs;
        if (span <= 0 || span > 90_000) throw new ArgumentOutOfRangeException(nameof(line), "重转区间须在 1 毫秒至 90 秒之间。");
        using var audio = TranscriptionAudio.Open(path);
        audio.CurrentTime = TimeSpan.FromMilliseconds(line.StartMs);
        var samples = TranscriptionAudio.SpeechSamples(audio, line.Channel);
        int target = (int)(span * 16);
        var pcm = new float[target];
        int filled = 0;
        while (filled < target)
        {
            token.ThrowIfCancellationRequested();
            int read = samples.Read(pcm.AsSpan(filled, target - filled));
            if (read == 0) break;
            filled += read;
        }
        var tempWav = Path.Combine(Path.GetTempPath(), $"calljot-sherpa-seg-{Guid.NewGuid():N}.wav");
        try
        {
            WritePcm16MonoWav(pcm.AsSpan(0, filled), tempWav);
            var raw = await RunOfflineCliAsync(exePath, model, modelPath, tokensPath, tempWav, 2, token);
            return string.Join("", ParseOutput(raw, line.Channel, line.StartMs, line.EndMs, model).Select(l => l.Text)).Trim();
        }
        finally { if (File.Exists(tempWav)) File.Delete(tempWav); }
    }

    private static async Task<string> RunOfflineCliAsync(string exePath, SherpaAsrModel model, string modelPath,
        string tokensPath, string wavPath, int threads, CancellationToken token)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add($"--tokens={tokensPath}");
        psi.ArgumentList.Add($"{model.ModelFlag}={modelPath}");
        psi.ArgumentList.Add($"--num-threads={threads}");
        psi.ArgumentList.Add(wavPath);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 sherpa-onnx-offline.exe。");
        using var cancel = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(token);
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"sherpa-onnx 识别失败（退出码 {process.ExitCode}）· {TrimError(error)}");
        return string.IsNullOrWhiteSpace(output) ? error : output;
    }

    private static string TrimError(string text)
    {
        var clean = text.Trim();
        return clean.Length > 240 ? clean[..240] + "…" : clean;
    }

    private static void WritePcm16MonoWav(ReadOnlySpan<float> samples, string path)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        const int sampleRate = 16000;
        int dataBytes = samples.Length * 2;
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVEfmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = Math.Clamp(samples[i], -1f, 1f);
            bw.Write((short)Math.Round(clamped * 32767f));
        }
    }

    [GeneratedRegex(@"<\|[^|>]{1,24}\|>")]
    private static partial Regex SpecialTag();

    internal static TranscriptLine[] ParseOutput(string rawOutput, SpeechChannel channel, long offsetMs, long durationMs, SherpaAsrModel model)
    {
        var jsonStart = rawOutput.IndexOf('{');
        var jsonEnd = rawOutput.LastIndexOf('}');
        if (jsonStart < 0 || jsonEnd <= jsonStart)
            return [];
        var json = rawOutput[jsonStart..(jsonEnd + 1)];
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string fullText = root.TryGetProperty("text", out var textEl) ? CleanText(textEl.GetString() ?? "") : "";
        if (fullText.Length == 0) return [];
        JsonElement tokensEl = default, timesEl = default;
        bool hasTokens = root.TryGetProperty("tokens", out tokensEl) && tokensEl.ValueKind == JsonValueKind.Array &&
            root.TryGetProperty("timestamps", out timesEl) && timesEl.ValueKind == JsonValueKind.Array &&
            tokensEl.GetArrayLength() == timesEl.GetArrayLength() && tokensEl.GetArrayLength() > 0;
        if (!hasTokens || model.Timing != TimingPrecision.Segment)
            return [new TranscriptLine(offsetMs, Math.Max(offsetMs + 1, durationMs), fullText, channel, TimingPrecision.Chunk)];

        var lines = new List<TranscriptLine>();
        var current = new StringBuilder();
        double segStart = -1, segEnd = 0;
        int count = tokensEl.GetArrayLength();
        for (int i = 0; i < count; i++)
        {
            string tok = SpecialTag().Replace(tokensEl[i].GetString() ?? "", "");
            double ts = timesEl[i].GetDouble();
            if (segStart < 0 && tok.Length > 0) segStart = ts;
            if (tok.Length > 0)
            {
                bool pauseBreak = segEnd > 0 && ts - segEnd >= 1.2 && current.Length > 0;
                if (pauseBreak)
                {
                    Flush(segStart, segEnd);
                    segStart = ts;
                }
                current.Append(tok);
                segEnd = ts;
                if (tok.AsSpan().IndexOfAny("。？！?!；;\n") >= 0 && current.Length >= 2)
                {
                    Flush(segStart, segEnd + 0.25);
                    segStart = -1;
                }
            }
        }
        if (current.Length > 0) Flush(Math.Max(0, segStart), Math.Max(segEnd + 0.3, segStart + 0.5));
        return lines.Count > 0 ? lines.ToArray()
            : [new TranscriptLine(offsetMs, Math.Max(offsetMs + 1, durationMs), fullText, channel, TimingPrecision.Chunk)];

        void Flush(double startSec, double endSec)
        {
            string text = CleanText(current.ToString());
            current.Clear();
            if (text.Length == 0) return;
            long s = offsetMs + Math.Max(0, (long)Math.Round(startSec * 1000));
            long e = offsetMs + Math.Max(s - offsetMs + 100, (long)Math.Round(endSec * 1000));
            if (durationMs > offsetMs && e > durationMs) e = durationMs;
            lines.Add(new TranscriptLine(s, Math.Max(s + 1, e), text, channel, TimingPrecision.Segment));
        }
    }

    private static string CleanText(string text) => SpecialTag().Replace(text, "").Trim();
}
