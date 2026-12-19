using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Plugins;

internal sealed partial class AIPlugin
{
    private TranscriptQueue queue = null!;
    private Dictionary<Guid, RecordingFile> available = [];
    private ITranscriptHost? Host => services as ITranscriptHost;

    private void InitializeQueue()
    {
        queue = new(Host?.Transcripts);
        queue.Restore();
        queue.Changed += RefreshJobs;
        workspace.BatchRequested += BatchAsync;
        workspace.OrderRequested += OrderAsync;
        workspace.VersionsRequested += VersionsAsync;
        workspace.RetryRequested += RetryAsync;
        workspace.ResumeRequested += ResumeAsync;
    }

    private async Task OrderAsync()
    {
        if (dialog != null) return;
        var items = new System.Collections.ObjectModel.ObservableCollection<TranscriptQueue.Work>(queue.Pending);
        if (items.Count < 2) { workspace.Status("需要至少两个待处理任务"); return; }
        bool paused = control.Manual;
        control.Set(manual: true);
        try
        {
            var list = new ListView { ItemsSource = items, DisplayMemberPath = "Title", CanReorderItems = true,
                CanDragItems = true, AllowDrop = true, MaxHeight = 300, SelectedIndex = 0 };
            var up = new Button { Content = "上移" };
            var down = new Button { Content = "下移" };
            var top = new Button { Content = "置顶" };
            var bottom = new Button { Content = "置底" };
            void Move(int delta)
            {
                int index = list.SelectedIndex;
                if (index < 0 || index + delta < 0 || index + delta >= items.Count) return;
                items.Move(index, index + delta);
                list.SelectedIndex = index + delta;
            }
            void MoveTo(int target)
            {
                int index = list.SelectedIndex;
                if (index < 0 || index == target || target < 0 || target >= items.Count) return;
                items.Move(index, target);
                list.SelectedIndex = target;
            }
            up.Click += (_, _) => Move(-1);
            down.Click += (_, _) => Move(1);
            top.Click += (_, _) => MoveTo(0);
            bottom.Click += (_, _) => MoveTo(items.Count - 1);
            var hint = new TextBlock { Text = $"共 {items.Count} 个待处理任务，可拖拽或使用按钮调整顺序。" };
            var body = new StackPanel { Width = 390, Spacing = 10, Children = { hint, list,
                new StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 8, Children = { top, up, down, bottom } } } };
            var edit = new ContentDialog { Title = "调整待处理任务顺序", Content = body, PrimaryButtonText = "应用", CloseButtonText = "取消" };
            if (await ShowAsync(edit, current?.Token ?? default) == ContentDialogResult.Primary) queue.Reorder(items.Select(w => w.Job.Id).ToArray());
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is InvalidOperationException or IOException) { notify(e.Message); }
        finally { control.Set(manual: paused); }
    }

    private void RefreshJobs() => workspace.SetJobs(queue.Jobs, available);

    public Task TranscribeAsync(RecordingFile file) => RunAsync("转写失败", token => ScheduleAsync([file], null, token));

    private Task RetryAsync(TranscriptJob job) => RunAsync("重试失败", token =>
    {
        if (!available.TryGetValue(job.MediaId, out var file)) throw new IOException("文件不在录制库中。");
        return ScheduleAsync([file], job, token);
    });

    private Task ResumeAsync() => RunAsync("恢复失败", async token =>
    {
        var waiting = queue.Jobs.Where(j => j.State == JobState.Waiting && available.ContainsKey(j.MediaId)).ToArray();
        if (waiting.Length == 0) { workspace.Status("暂无可恢复的任务"); return; }
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 275,
            ItemsSource = waiting.Select(j => $"{j.Percent}% · {j.Model} · {available[j.MediaId].Name}").ToArray() };
        var all = new Button { Content = "全选" };
        all.Click += (_, _) => list.SelectAll();
        var dialog = new ContentDialog { Title = "恢复等待中的任务", IsPrimaryButtonEnabled = false,
            Content = new StackPanel { Width = 380, Spacing = 10, Children = { new TextBlock { TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                Text = "按原顺序恢复，文件和转写设置须与原任务一致。将使用当前摘要设置，发送音频或文字前仍需分别确认。" }, all, list } },
            PrimaryButtonText = "恢复所选", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
        if (await ShowAsync(dialog, token) != ContentDialogResult.Primary) return;
        int skipped = 0;
        foreach (int index in list.SelectedRanges.OrderBy(r => r.FirstIndex).SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)))
        {
            token.ThrowIfCancellationRequested();
            var job = waiting[index];
            if (!available.TryGetValue(job.MediaId, out var file)) { skipped++; continue; }
            try
            {
                var plan = PlanFor(job.Automatic);
                plan = TranscriptQueue.RetryPlan(file, plan, job);
                if (plan.Speech == null && Negotiate(SpeechFeatures.Cancellation) == null)
                {
                    queue.Update(job.Id, JobState.Waiting, -1, "请先安装本地模型");
                    skipped++;
                    continue;
                }
                if (!queue.Enqueue(file, plan, ModelName(plan), job.Automatic, job)) skipped++;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                queue.Update(job.Id, JobState.Waiting, -1, e.Message);
                skipped++;
            }
        }
        if (skipped > 0) notify($"{skipped} 项未恢复，请在任务中心核对文件和模型。");
    }, showProgress: false);

    private Task BatchAsync() => RunAsync("批量转写失败", async token =>
    {
        var files = available.Values.ToArray();
        if (files.Length == 0) throw new InvalidOperationException("暂无可转写的录制。");
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 340,
            ItemsSource = files.Select(f => $"{f.Duration} · {f.Name}").ToArray() };
        var dialog = new ContentDialog { Title = "选择要转写的文件", Content = list, PrimaryButtonText = "加入队列",
            IsPrimaryButtonEnabled = false, CloseButtonText = "取消" };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count != 0;
        if (await ShowAsync(dialog, token) != ContentDialogResult.Primary) return;
        await ScheduleAsync(list.SelectedRanges.SelectMany(range => Enumerable.Range(range.FirstIndex, (int)range.Length))
            .Select(i => files[i]).ToArray(), null, token);
    }, showProgress: false);

    private Task VersionsAsync(RecordingFile file) => RunAsync("读取历史失败", async token =>
    {
        if (queue.Store is not { } store) throw new InvalidOperationException("历史版本需要启用本地资料库。");
        var versions = await Task.Run(() => store.Versions(file.MediaId), token);
        if (versions.Length == 0) { workspace.Status("这份录制还没有转写版本"); return; }
        var list = new ListView { MaxHeight = 340, SelectionMode = ListViewSelectionMode.Single,
            ItemsSource = versions.Select(v => $"{v.Created.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {v.Model} · {v.Lines.Length} 句").ToArray(), SelectedIndex = 0 };
        var dialog = new ContentDialog { Title = "历史版本", Content = list, PrimaryButtonText = "查看", CloseButtonText = "取消" };
        if (await ShowAsync(dialog, token) != ContentDialogResult.Primary || list.SelectedIndex < 0) return;
        var version = versions[list.SelectedIndex];
        workspace.ShowResult(file, version.Summary == null ? version.Text : $"摘要\r\n{version.Summary}\r\n\r\n转写原文\r\n{version.Text}", version.Id);
        workspace.Status($"{version.Created.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {version.Model}");
    }, showProgress: false);

    private string ModelName(InferencePlan plan) => plan.Speech?.Model ??
        (sherpa.Active is { } ch && sherpa.RuntimeInstalled && sherpa.ModelInstalled(ch) ? ch.Name : $"Whisper {models.Selected.Name}");
    private InferencePlan LocalOnly() => new(null, null, Hotwords.Prompt(Hotwords.Normalize(settings.Hotwords), ""), "")
        { Normalize = settings.NormalizeSpeech, Denoise = settings.DenoiseSpeech };

    public void EnqueueLocal(RecordingFile file)
    {
        if (shuttingDown || !settings.AutoTranscribe || queue.Store == null) return;
        try
        {
            var plan = LocalOnly().Personalize(file);
            if (queue.Enqueue(file, plan, ModelName(plan), true) && current == null) _ = RunAsync("本地转写失败", DrainAsync);
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException) { notify("自动转写未加入队列 · " + e.Message); }
    }

    private InferencePlan PlanFor(bool automatic) => automatic ? LocalOnly() : InferencePlan.Create(settings, workspace.Prompt, NetworkPolicy.Offline);

    private async Task ScheduleAsync(RecordingFile[] files, TranscriptJob? retry, CancellationToken token)
    {
        bool automatic = retry?.Automatic == true;
        var plan = PlanFor(automatic);
        if (retry != null) plan = TranscriptQueue.RetryPlan(files[0], plan, retry);
        bool sherpaReady = sherpa.Active is { } ch && sherpa.RuntimeInstalled && sherpa.ModelInstalled(ch);
        if (plan.Speech == null && !automatic && !sherpaReady && (models.Find(models.Selected) == null || models.IsInvalid(models.Selected)))
            if (!await ChooseModelAsync(token)) return;
        int skipped = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (!automatic && retry == null && queue.Jobs.Any(j => j.MediaId == file.MediaId && j.State is JobState.Failed or JobState.Waiting))
            {
                var choice = new ContentDialog { Title = "此文件已有未完成任务", Content = file.Name + "\n重试可复用成功分片。新建版本会从头处理。",
                    PrimaryButtonText = "新建版本", CloseButtonText = "跳过", DefaultButton = ContentDialogButton.Close };
                if (await ShowAsync(choice, token) != ContentDialogResult.Primary) { skipped++; continue; }
            }
            if (!queue.Enqueue(file, retry == null ? plan.Personalize(file) : plan, ModelName(plan), automatic, retry)) skipped++;
        }
        if (skipped != 0) notify($"已跳过 {skipped} 个重复或不可用的文件");
        if (files.Length > 1 && queue.Pending.Length > 1) await OrderAsync();
    }

    private async Task DrainAsync(CancellationToken token)
    {
        workspace.SetBusy(true);
        while (!token.IsCancellationRequested && queue.HasWork)
        {
            workspace.PauseState(control);
            await control.WaitAsync(token);
            bool sherpaReady = sherpa.Active != null && sherpa.RuntimeInstalled && sherpa.ModelInstalled(sherpa.Active);
            int limit = Math.Clamp(settings.LocalConcurrency, 1, 4);
            bool parallel = limit > 1 && queue.LocalReady && !sherpaReady && models.Preferred == null &&
                Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary is Whisper.net.LibraryLoader.RuntimeLibrary.Cpu or Whisper.net.LibraryLoader.RuntimeLibrary.CpuNoAvx;
            if (queue.Next() is not { } work) return;
            var batch = new List<TranscriptQueue.Work>(parallel ? limit : 1) { work };
            while (parallel && batch.Count < limit && queue.LocalReady && queue.Next() is { } extra) batch.Add(extra);
            try
            {
                if (batch.Count == 1) await ProcessOneAsync(batch[0]);
                else await Task.WhenAll(batch.Select(ProcessOneAsync));
            }
            finally { stage++; workspace.ClearSummaryPreview(); }
        }
        async Task ProcessOneAsync(TranscriptQueue.Work work)
        {
            try { await ProcessAsync(work, token); }
            catch (OperationCanceledException)
            {
                queue.Interrupt(work.Job.Id, shuttingDown);
                if (token.IsCancellationRequested) throw;
                workspace.Status("请求已取消");
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or NotSupportedException or TimeoutException or FormatException or HttpRequestException or
                System.Runtime.InteropServices.COMException or System.Security.Cryptography.CryptographicException or
                Whisper.net.WhisperModelLoadException or Whisper.net.WhisperProcessingException or DllNotFoundException or
                EntryPointNotFoundException or BadImageFormatException)
            {
                queue.Update(work.Job.Id, JobState.Failed, -1, e.Message);
                workspace.Status("任务失败 · " + e.Message, error: true);
            }
        }
    }

    private async Task ProcessAsync(TranscriptQueue.Work work, CancellationToken token)
    {
        var (file, job, plan) = work;
        if (!available.TryGetValue(file.MediaId, out var latest) || latest.RecordingId != file.RecordingId)
            throw new IOException("录制已移除或暂不可用。");
        file = latest;
        if (TranscriptQueue.Fingerprint(file, plan, job.Model) != job.Fingerprint)
            throw new IOException("文件或模型已变更，请重新选择。");
        TranscriptQueue.VerifyFile(file);
        workspace.Select(file);
        if (control.Recording) workspace.Status("录制优先 · 等待录制结束");
        await control.WaitAsync(token);
        if (plan.Speech is { } speech)
        {
            if (NetworkPolicy.Offline && !ModelSettings.IsLocalEndpoint(speech.Endpoint()))
                throw new InvalidOperationException("已切换为完全离线，远程转写已停止。");
            var consent = new ContentDialog
            {
                Title = "发送音频进行转写？", Content = plan.Consent(speech, file.Name) +
                    (file.SplitChannels == true ? "\n左右声道分别发送。" : "") + "长音频将分片发送。取消会停止后续上传。",
                PrimaryButtonText = "发送音频", SecondaryButtonText = "仅本地转写", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            var decision = await ShowAsync(consent, token);
            if (decision != ContentDialogResult.Primary)
            {
                queue.Update(job.Id, JobState.Cancelled, -1);
                if (decision == ContentDialogResult.Secondary)
                {
                    var local = plan with { Speech = null, Summary = null };
                    queue.Enqueue(file, local, ModelName(local), false);
                }
                return;
            }
        }
        var required = SpeechFeatures.Cancellation | (file.SplitChannels == true ? SpeechFeatures.SplitChannels : SpeechFeatures.None);
        if (plan.Speech == null && Negotiate(required)?.Model != job.Model)
        {
            queue.Update(job.Id, JobState.Waiting, -1, "请安装本地模型后重试");
            workspace.Status("等待本地模型，未发起下载");
            return;
        }
        var store = queue.Store;
        bool split = file.SplitChannels == true;
        string label = job.Model + (split ? " · 双轨" : "");
        int savedPercent = job.Percent;
        workspace.Status(label + " · 正在转写…");
        var progress = ProgressFor<int>(token, value =>
        {
            if (queue.Finished(job.Id)) return;
            if (!control.Manual && !control.Recording) workspace.Status($"{file.Name} · {label} · {value}%", value);
            if (value - savedPercent < 5 && value < 99) return;
            savedPercent = value;
            try { queue.Update(job.Id, JobState.Running, Math.Min(99, value)); }
            catch (IOException e)
            {
                current?.Cancel();
                notify("无法保存转写进度 · " + e.Message);
            }
        });
        TranscriptLine[] lines;
        workspace.PauseState(control);
        var checkpoints = new ChunkSession(control, store?.Chunks(job.Id) ?? [], (i, chunk) => store?.SaveChunk(job.Id, i, chunk),
            ProgressFor<string>(token, text =>
            {
                if (!queue.Finished(job.Id)) workspace.Draft(file.Name, text);
            }), plan.Normalize, plan.Denoise);
        using (var input = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            TranscriptQueue.VerifyFile(file);
            if (plan.Speech is { } selected)
            {
                lines = await new ModelClient(selected).TranscribeTimelineAsync(file.Path, split, plan.SpeechPrompt,
                    checkpoints.Completed, checkpoints.Save, progress, token, checkpoints);
            }
            else
            {
                if (sherpa.Active != null && sherpa.RuntimeInstalled && sherpa.ModelInstalled(sherpa.Active))
                {
                    lines = await Task.Run(() => sherpa.TranscribeTimelineAsync(file.Path, split, progress, token, checkpoints), token);
                }
                else
                {
                    var backend = ProgressFor<string>(token, message => { label += " · CPU"; workspace.Status(message); });
                    lines = await Task.Run(() => new LocalTranscriber(models).TranscribeTimelineAsync(file.Path, split, progress,
                        token, plan.SpeechPrompt, backend.Report, checkpoints), token);
                }
            }
        }
        await control.WaitAsync(token);
        if (plan.Summary != null)
        {
            stage++;
            workspace.ClearSummaryPreview();
            workspace.PauseState(null);
        }
        token.ThrowIfCancellationRequested();
        string text = TranscriptQueue.Format(lines, split && file.Source is "微信" or "QQ" ? file.Contact : null);
        var version = new TranscriptVersion(job.Id, file.RecordingId, file.MediaId, DateTimeOffset.UtcNow, job.Model, text, lines);
        if (store != null) await Task.Run(() => store.SaveVersion(version), token);
        else if (text.Length > 0) await services.SaveTextAsync(file, text, null);
        queue.Update(job.Id, JobState.Complete, 100);
        workspace.ShowResult(file, text, store == null ? null : version.Id);
        Host?.RefreshLibrary();
        workspace.Status(text.Length == 0 ? "未识别到语音" : NetworkPolicy.Offline && settings.Service(ModelMode.Chat).Enabled && plan.Summary == null && !job.Automatic
            ? "已完成转写，完全离线模式下跳过远程摘要" : "转写完成，请核对原音");
        try
        {
            if (text.Length == 0 || plan.Summary is not { } digest) return;
            if (NetworkPolicy.Offline && !ModelSettings.IsLocalEndpoint(digest.Endpoint()))
                throw new InvalidOperationException("已切换为完全离线，未向远程服务发送文字。");
            IReadOnlyList<TimeSpan>? bookmarks = null;
            if (file.Length is { } length)
            {
                try { bookmarks = services.LoadHistory(file, length).Bookmarks; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notify("无法读取重点标记，本次不附带标记。"); }
            }
            var consent = new ContentDialog
            {
                Title = "发送文字生成摘要？", Content = plan.Consent(digest, file.Name, bookmarks?.Count ?? 0) +
                    (split && !string.IsNullOrWhiteSpace(file.Contact) ? "\n分轨文字可能包含联系人显示名。" : "") + "\n长文本会分段整理并合并。",
                PrimaryButtonText = "发送文字", CloseButtonText = "仅保留转写", DefaultButton = ContentDialogButton.Close
            };
            if (await ShowAsync(consent, token) != ContentDialogResult.Primary)
            {
                workspace.Status("已保留转写，未发送文字");
                return;
            }
            workspace.Status($"{digest.Model} · 正在整理文字…");
            var updates = ProgressFor<string>(token, workspace.AppendSummary);
            var summary = await LongSummary.GenerateAsync(new ModelClient(digest), digest, text, token, plan.SummaryPrompt, updates, bookmarks);
            token.ThrowIfCancellationRequested();
            workspace.ShowResult(file, $"{digest.ActivePreset}\r\n{summary}\r\n\r\n转写原文\r\n{text}", store == null ? null : version.Id);
            if (store is ISummaryStore history) await Task.Run(() => history.SaveSummary(new(Guid.NewGuid(), version.Id, DateTimeOffset.UtcNow, digest.ActivePreset, digest.Model, summary)), token);
            else if (store != null) await Task.Run(() => store.SaveVersion(version with { Summary = summary }), token);
            else await services.SaveTextAsync(file, text, summary);
            Host?.RefreshLibrary();
            workspace.Status("转写和摘要已完成");
        }
        catch (OperationCanceledException) { workspace.Status("已取消整理，已保留转写"); }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or TimeoutException or ArgumentException)
        {
            workspace.Status("整理失败，已保留转写 · " + e.Message, error: true);
        }
        finally
        {
            if (store != null && !shuttingDown && text.Length != 0) Completed?.Invoke(file, version.Id);
        }
    }
}
