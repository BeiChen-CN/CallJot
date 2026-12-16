using CallJot.Plugins;

namespace CallJot.Storage;

internal enum ReviewStep { Finish, Summary, Labels, Tasks, Export, Review }
internal enum ReviewCondition { Always, HasText, HasSummary, HasBookmarks }
internal sealed record ReviewRule(ReviewStep Step, ReviewCondition When, ReviewStep Success, ReviewStep Failure);

internal sealed class ReviewWorkflow(ReviewStep start, IReadOnlyList<ReviewRule> rules)
{
    internal static string Label(ReviewStep step) => step switch
    {
        ReviewStep.Summary => "请求摘要", ReviewStep.Labels => "标题标签", ReviewStep.Tasks => "核对待办",
        ReviewStep.Export => "导出笔记", ReviewStep.Review => "定位待复核句", _ => "结束"
    };
    internal static string Condition(ReviewCondition condition) => condition switch
    {
        ReviewCondition.HasText => "有文字", ReviewCondition.HasSummary => "有摘要", ReviewCondition.HasBookmarks => "有书签", _ => "始终"
    };
    internal string Preview()
    {
        if (start == ReviewStep.Finish || !Enum.IsDefined(start) || rules.Any(r => !Enum.IsDefined(r.Step) || r.Step == ReviewStep.Finish || !Enum.IsDefined(r.When)) ||
            rules.DistinctBy(r => r.Step).Count() != rules.Count) throw new InvalidDataException("请选择起点，每种操作只能出现一次。");
        HashSet<ReviewStep> visited = [], path = [];
        var order = new List<ReviewRule>();
        void Visit(ReviewStep step)
        {
            if (step == ReviewStep.Finish || visited.Contains(step)) return;
            var rule = rules.FirstOrDefault(r => r.Step == step) ?? throw new InvalidDataException("引用了不存在的步骤。");
            if (!path.Add(step)) throw new InvalidDataException("流程存在循环，请修改成功或失败分支。");
            order.Add(rule);
            Visit(rule.Success);
            Visit(rule.Failure);
            path.Remove(step);
            visited.Add(step);
        }
        Visit(start);
        return string.Join("\n\n", order.Select(r => $"{Label(r.Step)} · {Condition(r.When)}\n成功 → {Label(r.Success)}\n跳过或失败 → {Label(r.Failure)}"));
    }

    internal async Task<string> RunAsync(Func<ReviewCondition, bool> matches, Func<ReviewStep, Task<bool>> run, CancellationToken token)
    {
        Preview();
        var results = new List<string>();
        var current = start;
        while (current != ReviewStep.Finish)
        {
            token.ThrowIfCancellationRequested();
            var rule = rules.Single(r => r.Step == current);
            bool applicable = matches(rule.When);
            bool ok = false;
            string detail;
            try
            {
                ok = applicable && await run(current);
                detail = ok ? "完成" : applicable ? "未确认" : "条件未满足";
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or TimeoutException or HttpRequestException)
            { detail = e.Message; }
            results.Add(Label(current) + " · " + detail);
            current = ok ? rule.Success : rule.Failure;
        }
        return string.Join("\n", results);
    }
}
