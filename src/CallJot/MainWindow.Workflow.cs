using CallJot.Plugins;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private CancellationTokenSource? reviewFlow;
    private async void RunWorkflow(object sender, RoutedEventArgs args)
    {
        if (reviewFlow != null || version is not { } selected || Database is not { } db || transcriptFile is not { } file || shielded || exiting) return;
        using var cancel = reviewFlow = new();
        try
        {
            var steps = Enum.GetValues<ReviewStep>();
            var conditions = Enum.GetValues<ReviewCondition>();
            ComboBox StepPicker(string header, ReviewStep step) => new() { Header = header, ItemsSource = steps.Select(ReviewWorkflow.Label).ToArray(), SelectedIndex = (int)step };
            var first = StepPicker("起点", ReviewStep.Summary);
            var panel = new StackPanel { Width = 410, Spacing = 10, Children = { first } };
            var rules = new List<Func<ReviewRule>>();
            foreach (var step in steps.Skip(1))
            {
                var when = new ComboBox { Header = "条件", ItemsSource = conditions.Select(ReviewWorkflow.Condition).ToArray(), SelectedIndex = 1 };
                var success = StepPicker("成功", step switch { ReviewStep.Summary => ReviewStep.Labels, ReviewStep.Labels => ReviewStep.Tasks, ReviewStep.Tasks => ReviewStep.Export, _ => ReviewStep.Finish });
                var failure = StepPicker("跳过或失败", step == ReviewStep.Summary ? ReviewStep.Labels : ReviewStep.Finish);
                var grid = new Grid { ColumnSpacing = 6 };
                foreach (var control in new[] { when, success, failure })
                {
                    grid.ColumnDefinitions.Add(new());
                    Grid.SetColumn(control, grid.Children.Count);
                    control.HorizontalAlignment = HorizontalAlignment.Stretch;
                    grid.Children.Add(control);
                }
                panel.Children.Add(LibraryText(ReviewWorkflow.Label(step)));
                panel.Children.Add(grid);
                rules.Add(() => new(step, conditions[when.SelectedIndex], steps[success.SelectedIndex], steps[failure.SelectedIndex]));
            }
            var hint = LibraryText("仅处理当前版本。每项操作最多执行一次，远程发送仍需确认。");
            var editor = new ContentDialog { Title = "自定义工作流", Content = new StackPanel { Spacing = 8, Children = { hint, new ScrollViewer { MaxHeight = 360, Content = panel } } },
                PrimaryButtonText = "预览流程", CloseButtonText = "取消" };
            ReviewWorkflow? workflow = null;
            string preview = "";
            editor.PrimaryButtonClick += (_, e) =>
            {
                workflow = new(steps[first.SelectedIndex], rules.Select(rule => rule()).ToArray());
                try { preview = workflow.Preview(); }
                catch (InvalidDataException error) { e.Cancel = true; hint.Text = error.Message; }
            };
            if (await ShowDialogAsync(editor) != ContentDialogResult.Primary || workflow == null || !await ConfirmLibrary("执行此流程？", preview, "执行")) return;
            var draft = selected;
            bool Matches(ReviewCondition condition) => condition switch
            {
                ReviewCondition.HasSummary => !string.IsNullOrWhiteSpace(draft.Summary),
                ReviewCondition.HasText => !string.IsNullOrWhiteSpace(draft.Text),
                ReviewCondition.HasBookmarks => db.LoadHistory(file.MediaId).Bookmarks.Length > 0,
                _ => true
            };
            async Task<bool> Run(ReviewStep step)
            {
                if (shielded || exiting || captureBusy || version != selected || activePage != TranscriptPage) throw new OperationCanceledException();
                switch (step)
                {
                    case ReviewStep.Summary:
                        if (ai == null && plugins.Enabled(ExtensionId.AI)) LoadAi();
                        if (ai is not ISummaryGenerator generator) throw new InvalidOperationException("缺少 AI 插件");
                        var revision = await generator.GenerateAsync(draft, cancel.Token);
                        if (revision == null) return false;
                        cancel.Token.ThrowIfCancellationRequested();
                        await WriteLibrary(() => Task.Run(() => db.SaveSummary(revision)));
                        draft = draft with { Summary = revision.Text };
                        return true;
                    case ReviewStep.Tasks:
                        var before = db.Tasks(file.MediaId);
                        await ManageCommitments(db, file);
                        return !before.SequenceEqual(db.Tasks(file.MediaId));
                    case ReviewStep.Labels:
                        return await ManageLabels(db, file);
                    case ReviewStep.Export:
                        return await ExportDraftAsync(file, draft, ".md");
                    case ReviewStep.Review:
                        return await ReviewSuggestionsAsync();
                    default: throw new InvalidDataException("未知工作流操作");
                }
            }
            var result = await workflow.RunAsync(Matches, Run, cancel.Token);
            if (shielded || exiting) return;
            if (draft != selected && version == selected) await OpenTranscriptAsync(file, draft.Id);
            await ShowDialogAsync(new ContentDialog { Title = "工作流结果", Content = LibraryText(result), CloseButtonText = "关闭" });
        }
        catch (OperationCanceledException) { if (!exiting && !shielded) ShowError("工作流已停止，已保存内容仍可查看。"); }
        catch (Exception e) when (LibraryError(e) || e is HttpRequestException or TimeoutException)
        { if (!shielded && !exiting) ShowError("工作流未完成 · " + e.Message); }
        finally { reviewFlow = null; }
    }
}
