namespace CallJot.Transcription;

internal sealed class ModelLibrary(string dataDirectory, string appDirectory)
{
    private readonly string selectionFile = Path.Combine(dataDirectory, "whisper-model.txt");
    private readonly HashSet<WhisperModel> invalid = [];
    private readonly SemaphoreSlim verification = new(1, 1);
    private WhisperModel? selected;
    private readonly record struct VerifiedFile(WhisperModel Model, string Path, long Bytes, DateTime Modified)
    {
        internal static VerifiedFile Capture(WhisperModel model, string path)
        {
            var file = new FileInfo(path);
            return new(model, path, file.Length, file.LastWriteTimeUtc);
        }
    }
    private VerifiedFile? verified;

    internal WhisperModel Selected
    {
        get
        {
            selected ??= ReadSelection();
            if (Find(selected) != null) return selected;
            if (Find(WhisperModel.Base) != null) return selected = WhisperModel.Base;
            return selected = WhisperModel.All.FirstOrDefault(model => Find(model) != null) ?? WhisperModel.Base;
        }
    }

    private WhisperModel ReadSelection()
    {
        try
        {
            if (File.Exists(selectionFile))
            {
                string id = File.ReadAllText(selectionFile).Trim();
                return WhisperModel.All.FirstOrDefault(model => model.Id == id) ?? WhisperModel.Base;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return WhisperModel.Base; }
        return WhisperModel.Base;
    }

    private string Cached(WhisperModel model) => Path.Combine(dataDirectory, "Models", model.FileName);
    internal InferenceHardware Hardware() => InferenceHardware.Read(dataDirectory);
    internal string DataDirectory => dataDirectory;
    internal int CudaReserveMiB { get; set; }
    private string Preference => Path.Combine(dataDirectory, "inference-backend.txt");
    internal RuntimePackage? Preferred => File.Exists(Preference) ? RuntimePackage.All.FirstOrDefault(p => p.Id == File.ReadAllText(Preference)) : null;
    internal void SelectBackend(RuntimePackage? package)
    {
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(Preference, package?.Id ?? "cpu");
    }

    internal async Task PrepareBackendAsync(CancellationToken token, Action<string>? status)
    {
        var preferred = Preferred;
        if (Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary == null)
        {
            if (preferred != null)
            {
                try { await preferred.PrepareAsync(dataDirectory, Path.GetDirectoryName(typeof(Whisper.net.WhisperFactory).Assembly.Location)!, token); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    status?.Invoke("加速包不可用，已回退 CPU · " + e.Message);
                    preferred = null;
                }
            }
            Whisper.net.LibraryLoader.RuntimeOptions.RuntimeLibraryOrder = preferred == null
                ? [Whisper.net.LibraryLoader.RuntimeLibrary.Cpu, Whisper.net.LibraryLoader.RuntimeLibrary.CpuNoAvx]
                : [preferred.Backend, Whisper.net.LibraryLoader.RuntimeLibrary.Cpu, Whisper.net.LibraryLoader.RuntimeLibrary.CpuNoAvx];
        }
    }

    internal string? Find(WhisperModel model)
    {
        string cached = Cached(model);
        if (File.Exists(cached)) return cached;
        string bundled = Path.Combine(appDirectory, "Models", model.FileName);
        return File.Exists(bundled) ? bundled : null;
    }

    internal bool IsInvalid(WhisperModel model) => invalid.Contains(model);

    internal Plugins.SpeechCapabilities? Negotiate(Plugins.SpeechFeatures required)
    {
        var model = Selected;
        var capabilities = model.Capabilities;
        return capabilities.Supports(required) && !IsInvalid(model) && Find(model) != null ? capabilities : null;
    }

    internal bool CanRemove(WhisperModel model) => File.Exists(Cached(model));
    internal long PartialSize(WhisperModel model) => new FileInfo(Cached(model) + ".partial") is { Exists: true } file ? file.Length : 0;
    internal void Remove(WhisperModel model)
    {
        string path = Cached(model);
        if (!File.Exists(path)) throw new InvalidOperationException("只能移除下载或导入的模型。");
        using var lease = new FileStream(path + ".partial.lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        File.Delete(path);
        invalid.Remove(model);
        verified = null;
        if (selected?.Id == model.Id)
        {
            selected = null;
            File.Delete(selectionFile);
        }
    }

    internal async Task<string> VerifiedPathAsync(WhisperModel model, CancellationToken token, IProgress<long>? progress = null)
    {
        await verification.WaitAsync(token);
        try { return await VerifyCoreAsync(model, token, progress); }
        finally { verification.Release(); }
    }

    private async Task<string> VerifyCoreAsync(WhisperModel model, CancellationToken token, IProgress<long>? progress)
    {
        token.ThrowIfCancellationRequested();
        string path = Find(model) ?? throw new FileNotFoundException($"找不到 {model.FileName}，请重新下载或导入。");
        var stamp = VerifiedFile.Capture(model, path);
        // Always recheck an explicit verification. Transcription can reuse an unchanged verified file.
        if (progress == null && verified == stamp) return path;
        if (!await model.VerifyAsync(path, progress, token))
        {
            verified = null;
            invalid.Add(model);
            throw new InvalidDataException($"Whisper {model.Name} 校验失败，请重新下载或导入。");
        }
        invalid.Remove(model);
        verified = stamp;
        return path;
    }

    internal async Task UseAsync(WhisperModel model, bool download, bool mirror, string? import,
        IProgress<long> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (import != null || download)
        {
            string path = Cached(model);
            if (import != null) await model.ImportAsync(import, path, progress, token);
            else await model.DownloadAsync(path, mirror, progress, token);
            invalid.Remove(model);
            verified = VerifiedFile.Capture(model, path);
        }
        else
        {
            await VerifiedPathAsync(model, token, progress);
            if (selected == model) return;
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(dataDirectory);
        string temp = selectionFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, model.Id);
            File.Move(temp, selectionFile, true);
            selected = model;
        }
        finally { File.Delete(temp); }
    }
}
