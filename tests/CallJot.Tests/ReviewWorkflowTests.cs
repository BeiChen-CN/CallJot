using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public class ReviewWorkflowTests
{
    [TestMethod]
    public async Task InvalidCyclesAndDuplicateRequestsAreRejectedBeforeInvokingAnyStep()
    {
        int executed = 0;
        var first = new ReviewRule(ReviewStep.Summary, ReviewCondition.Always, ReviewStep.Tasks, ReviewStep.Finish);
        var cycle = new ReviewRule(ReviewStep.Tasks, ReviewCondition.Always, ReviewStep.Finish, ReviewStep.Summary);
        foreach (var rules in new[] { new[] { first, cycle }, new[] { first, first }, new[] { first } })
        {
            var workflow = new ReviewWorkflow(ReviewStep.Summary, rules);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => workflow.RunAsync(_ => true, _ => { executed++; return Task.FromResult(true); }, default));
        }
        Assert.AreEqual(0, executed);
    }

    [TestMethod]
    public async Task FailedDispatchRunsOnlyTheFallbackAndHonorsConditions()
    {
        var flow = new ReviewWorkflow(ReviewStep.Summary, new ReviewRule[] {
            new(ReviewStep.Summary, ReviewCondition.HasText, ReviewStep.Export, ReviewStep.Tasks),
            new(ReviewStep.Tasks, ReviewCondition.HasSummary, ReviewStep.Finish, ReviewStep.Review),
            new(ReviewStep.Review, ReviewCondition.Always, ReviewStep.Finish, ReviewStep.Finish),
            new(ReviewStep.Export, ReviewCondition.Always, ReviewStep.Finish, ReviewStep.Finish) });
        var executed = new List<ReviewStep>();
        string report = await flow.RunAsync(when => when != ReviewCondition.HasSummary, step =>
        {
            executed.Add(step);
            return step == ReviewStep.Summary ? throw new HttpRequestException("服务不可用") : Task.FromResult(true);
        }, default);
        CollectionAssert.AreEqual(new[] { ReviewStep.Summary, ReviewStep.Review }, executed);
        Assert.Contains("服务不可用", report);
        Assert.Contains("条件未满足", report);
    }
}
