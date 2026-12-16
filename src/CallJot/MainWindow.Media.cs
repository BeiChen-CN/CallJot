using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer compressionTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private CancellationTokenSource? compression;
    private Task compressionWork = Task.CompletedTask;
    private readonly HashSet<Guid> compressionAttempts = [];

    private async Task CompressionSettingsAsync(LibraryDatabase db)
    {
        int[] days = [0, 30, 90, 180, 365];
        var age = new ComboBox { Header = "历史 WAV 无损压缩", ItemsSource = days.Select(n => n == 0 ? "关闭" : $"超过 {n} 天").ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(days, current.Settings.CompressionDays)) };
        var preview = new ListView { SelectionMode = ListViewSelectionMode.None, MaxHeight = 200 };
        var hint = LibraryText("");
        var body = new StackPanel { Width = 395, Spacing = 10, Children = { age, hint, preview,
            LibraryText("每 5 分钟空闲时处理一份 48 kHz 双声道录制。仅在 FLAC 更小且逐样本一致时将原件移入回收站。跳过引用、收藏、置顶和受保护的文件。回收站清理前仍占用原空间。") } };
        var files = db.Query();
        void ShowCandidates()
        {
            var candidates = files.Where(f => LibraryDatabase.CanCompress(f, days[age.SelectedIndex], DateTimeOffset.Now)).ToArray();
            hint.Text = $"候选 {candidates.Length} 份 · {RecordingFile.FormatSize(candidates.Sum(f => f.Bytes))}";
            preview.ItemsSource = candidates.Select(f => f.Name).ToArray();
        }
        age.SelectionChanged += (_, _) => ShowCandidates();
        ShowCandidates();
        if (await ShowDialogAsync(new ContentDialog { Title = "历史录音自动压缩", Content = body, PrimaryButtonText = "确认规则", CloseButtonText = "取消" })
            != ContentDialogResult.Primary || exiting) return;
        compression?.Cancel();
        if (await Configure(current.Settings with { CompressionDays = days[age.SelectedIndex] }))
        {
            compressionAttempts.Clear();
            RefreshCompression();
        }
    }

    private void RefreshCompression()
    {
        if (current.Settings.CompressionDays > 0 && !exiting) compressionTimer.Start();
        else compressionTimer.Stop();
    }

    private void CompressNext(object? sender, object args)
    {
        if (captureBusy || shielded || exiting || activePlayer != null || Database is not { } db ||
            !compressionWork.IsCompleted || !libraryWork.IsCompleted || !clipWork.IsCompleted) return;
        int days = current.Settings.CompressionDays;
        var now = DateTimeOffset.Now;
        var next = recordings.FirstOrDefault(f => !compressionAttempts.Contains(f.MediaId) && LibraryDatabase.CanCompress(f, days, now));
        if (next == null) return;
        compressionAttempts.Add(next.MediaId);
        compressionWork = RunAsync();
        async Task RunAsync()
        {
            using var cancel = compression = new();
            try
            {
                if (await Task.Run(() => db.Compress(next, days, now, cancel.Token)) && !exiting) ReloadList();
            }
            catch (OperationCanceledException) { compressionAttempts.Remove(next.MediaId); }
            catch (Exception e) when (LibraryError(e)) { if (!exiting && !shielded) ShowError("历史录音压缩未完成 · " + e.Message); }
            finally { compression = null; }
        }
    }

    private async Task EditMediaAsync(RecordingFile file)
    {
        if (captureBusy || !file.Playable || clipExport != null) return;
        var clips = new List<MediaSlice>();
        var sources = recordings.Where(f => f.Playable && f.IsVideo == file.IsVideo).ToArray();
        var source = new ComboBox { Header = "源文件", ItemsSource = sources.Select(f => f.Name).ToArray(), SelectedIndex = Array.IndexOf(sources, file), HorizontalAlignment = HorizontalAlignment.Stretch };
        var from = new NumberBox { Header = "开始（秒）", Minimum = 0, Width = 140, Value = 0 };
        var end = new NumberBox { Header = "结束（秒）", Minimum = 0, Width = 140, Value = file.Length!.Value.TotalSeconds };
        source.SelectionChanged += (_, _) => { if (source.SelectedIndex >= 0) { from.Value = 0; end.Value = sources[source.SelectedIndex].Length!.Value.TotalSeconds; } };
        var add = new Button { Content = "追加" };
        var remove = new Button { Content = "移除选中段" };
        var list = new ListView { MaxHeight = 140 };
        var output = new ComboBox { Header = "另存格式", ItemsSource = file.IsVideo ? Enum.GetNames<VideoFormat>() : Enum.GetNames<AudioFormat>(), SelectedIndex = 0 };
        var status = LibraryText("按追加顺序合并。原文件保持不变。");
        var body = new StackPanel { Width = 404, Spacing = 8, Children = { source, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
            Children = { from, end, add } }, list, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { output, remove } }, status } };
        var dialog = new ContentDialog { Title = "裁剪、合并与转码", Content = new ScrollViewer { Content = body, MaxHeight = 440 },
            PrimaryButtonText = "生成预览", IsPrimaryButtonEnabled = false, CloseButtonText = "取消" };
        void Update()
        {
            list.ItemsSource = clips.ToArray();
            list.SelectedIndex = clips.Count - 1;
            dialog.IsPrimaryButtonEnabled = remove.IsEnabled = clips.Count > 0;
            status.Text = $"{clips.Count} 段 · 合计 {clips.Sum(c => (c.End - c.Start).TotalSeconds):F3} 秒";
        }
        Update();
        add.Click += (_, _) =>
        {
            if (source.SelectedIndex < 0 || !double.IsFinite(from.Value) || !double.IsFinite(end.Value)) return;
            var chosen = sources[source.SelectedIndex];
            if (end.Value - from.Value < .25 || end.Value > chosen.Length!.Value.TotalSeconds || from.Value < 0)
            { status.Text = "区间超出原文件或不足 0.25 秒。"; return; }
            clips.Add(new(chosen, TimeSpan.FromSeconds(from.Value), TimeSpan.FromSeconds(end.Value)));
            Update();
        };
        remove.Click += (_, _) => { if (list.SelectedIndex >= 0) clips.RemoveAt(list.SelectedIndex); Update(); };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting || captureBusy || shielded) return;
        var profile = current.Settings.Recording;
        profile = file.IsVideo ? profile with { Video = (VideoFormat)output.SelectedIndex } : profile with { Audio = (AudioFormat)output.SelectedIndex };
        var folder = await PickFolder("选择成片保存位置");
        if (folder == null || exiting || captureBusy || shielded) return;
        NetworkPolicy.RequireLocal(folder);
        string target = Path.Combine(folder, $"片段-{DateTime.Now:yyyyMMdd-HHmmss}" + profile.Extension(file.IsVideo));
        using var cancel = clipExport = new();
        DetachPlayer();
        string previewFolder = Path.Combine(folder, ".calljot", Guid.NewGuid().ToString("N"));
        string preview = Path.Combine(previewFolder, "preview" + profile.Extension(file.IsVideo));
        try
        {
            Directory.CreateDirectory(previewFolder);
            clipWork = Task.Run(() => MediaEdit.RenderAsync(clips, profile, preview, cancel.Token));
            await clipWork;
            if (exiting || captureBusy || shielded) return;
            var sample = RecordingStore.Read(new FileInfo(preview));
            if (!sample.Playable) throw new InvalidDataException("无法读取成片预览。");
            var media = new MediaPlayerElement { Width = 400, Height = sample.IsVideo ? 230 : 110, AreTransportControlsEnabled = true };
            using (var decoded = Audio.OpusStream.IsOpus(preview) ? new Playback.OpusPlaybackStream(preview).AsRandomAccessStream() : null)
            using (var movie = decoded != null ? Windows.Media.Core.MediaSource.CreateFromStream(decoded, "audio/wav") :
                       Windows.Media.Core.MediaSource.CreateFromStorageFile(await Windows.Storage.StorageFile.GetFileFromPathAsync(preview)))
            using (var player = new Windows.Media.Playback.MediaPlayer { AutoPlay = false, Source = movie })
            {
                media.SetMediaPlayer(player);
                var confirm = new ContentDialog { Title = $"成片预览 · {sample.Format} · {sample.Duration}", Content = media,
                    PrimaryButtonText = "另存成片", CloseButtonText = "放弃" };
                using var registration = cancel.Token.Register(() => DispatcherQueue.TryEnqueue(() => confirm.Hide()));
                try
                {
                    if (await ShowDialogAsync(confirm) != ContentDialogResult.Primary || exiting || shielded || captureBusy) return;
                }
                finally { media.SetMediaPlayer(null); player.Source = null; }
            }
            File.Move(preview, target);
            ReloadList();
            ShowError("已另存 · " + target);
        }
        catch (OperationCanceledException) { if (!exiting) ShowError("片段生成已取消。"); }
        finally
        {
            clipWork = Task.CompletedTask;
            clipExport = null;
            File.Delete(preview);
            if (Directory.Exists(previewFolder)) Directory.Delete(previewFolder);
        }
    }
}
