using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CallJot.Plugins;

namespace CallJot.Storage;

internal sealed record ReviewScope(IReadOnlySet<Guid> Selected, DateOnly From, DateOnly To, TimeZoneInfo Zone,
    Guid? Profile = null, Guid? Partner = null);
internal sealed record ReviewCall(RecordingFile File, TranscriptVersion? Draft, Commitment[] Tasks, string? Card, bool Hidden)
{
    internal string CardPreview()
    {
        if (Card != null) return Card;
        var body = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(File.Title)) body.AppendLine(File.Title);
        if (File.Tags.Length != 0) body.AppendLine("主题 · " + File.Tags);
        if (!string.IsNullOrWhiteSpace(Draft?.Summary)) body.AppendLine(Draft.Summary);
        else if (Draft != null)
        {
            foreach (var line in Draft.Lines.Where(l => l.Favorite || l.Text.Contains("决定", StringComparison.Ordinal) ||
                l.Text.Contains("结论", StringComparison.Ordinal) || l.Text.Contains("确认", StringComparison.Ordinal)).Take(3))
                body.AppendLine("原句 · " + line.Text);
        }
        foreach (var task in Tasks) body.AppendLine(task.ToString());
        return body.ToString().TrimEnd();
    }
}
internal sealed record ReviewCitation(ReviewCall Call, TranscriptLine Line, string Detail)
{
    internal string Origin
    {
        get
        {
            var file = Call.File;
            string time = Line.Precision == TimingPrecision.Unknown ? "无时码" : RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(Line.StartMs));
            string speaker = Line.Speaker(file.Contact);
            string origin = $"{file.Created.ToLocalTime():yyyy-MM-dd HH:mm} · {file.Source} · {time}";
            if (speaker.Length > 0) origin += " · " + speaker;
            return Detail.Length == 0 ? origin : origin + " · " + Detail;
        }
    }
    public override string ToString() => $"{Origin}\n{Line.Text}";
}
internal sealed record DayUsage(DateOnly Date, string Source, int Calls, TimeSpan Duration);

internal static partial class CallReview
{
    internal static DateOnly Date(DateTimeOffset value, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(value, zone).Date);
    internal static DateTimeOffset Midnight(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return new(local, zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local));
    }

    internal static IEnumerable<DayUsage> Daily(IEnumerable<ReviewCall> calls, ReviewScope scope)
    {
        var days = new Dictionary<(DateOnly, string), (int Count, TimeSpan Length)>();
        foreach (var call in calls.DistinctBy(c => c.File.RecordingId))
        {
            var file = call.File;
            if (call.Hidden || file.Protected || file.OriginalPath != null || !scope.Selected.Contains(file.RecordingId)) continue;
            var start = file.Created;
            var end = start + (file.Length ?? TimeSpan.Zero);
            var first = Date(start, scope.Zone);
            var day = first < scope.From ? scope.From : first;
            for (; day <= scope.To; day = day.AddDays(1))
            {
                var midnight = Midnight(day, scope.Zone);
                if (midnight >= end && day != first) break;
                var next = Midnight(day.AddDays(1), scope.Zone);
                var part = (end < next ? end : next) - (start > midnight ? start : midnight);
                var key = (day, file.Source);
                var old = days.GetValueOrDefault(key);
                days[key] = (old.Count + (day == first ? 1 : 0), old.Length + (part > TimeSpan.Zero ? part : TimeSpan.Zero));
                if (next >= end) break;
            }
        }
        return days.OrderBy(p => p.Key.Item1).ThenBy(p => p.Key.Item2).Select(p => new DayUsage(p.Key.Item1, p.Key.Item2, p.Value.Count, p.Value.Length));
    }

    internal static ReviewCitation[] Ask(IEnumerable<ReviewCall> calls, string question) => calls
        .Where(call => !call.Hidden && call.Draft != null && !call.File.Protected && call.File.OriginalPath == null)
        .SelectMany(call => CallEvidence.Find(call.Draft!, question).Take(3).Select(line => new ReviewCitation(call, line, "")))
        .OrderByDescending(hit => hit.Call.File.Created).Take(50).ToArray();

    [GeneratedRegex(@"(?<topic>预算|报价|费用|成本|金额|数量|单价|收入|工期|周期|时长|折扣|价格|总价|需求量|交付量)[为是约共计：: \t]*" +
        CommitmentFacts.QuantityPattern, RegexOptions.CultureInvariant)]
    private static partial Regex MetricExpression();

    internal static IEnumerable<ReviewCitation> Metrics(IEnumerable<ReviewCall> calls)
    {
        var last = new Dictionary<(string Topic, string Unit), (Guid Id, decimal Value)>();
        foreach (var call in calls.Where(c => !c.Hidden && c.Draft != null && !c.File.Protected && c.File.OriginalPath == null).OrderBy(c => c.File.Created))
        foreach (var line in call.Draft!.Lines)
        foreach (Match match in MetricExpression().Matches(line.Text))
        {
            string topic = match.Groups["topic"].Value;
            if (!CommitmentFacts.TryQuantity(match, out var amount, out string unit) || Math.Abs(amount) > decimal.MaxValue / 2)
            { yield return new(call, line, topic + " · 数值或币种待确认"); continue; }
            if (unit.Length == 0) { yield return new(call, line, topic + " · 单位待确认"); continue; }
            var key = (topic, unit);
            string change = "";
            if (last.TryGetValue(key, out var prior) && prior.Id != call.File.RecordingId)
            {
                decimal delta = amount - prior.Value;
                change = $" · 较上次 {(delta > 0 ? "+" : "")}{delta.ToString("G29", CultureInfo.InvariantCulture)}{(unit == "%" ? " 个百分点" : unit)}";
            }
            last[key] = (call.File.RecordingId, amount);
            yield return new(call, line, $"{topic} {amount.ToString("G29", CultureInfo.InvariantCulture)}{unit}{change}");
        }
    }

    internal static string Report(IEnumerable<ReviewCall> calls, ReviewScope scope, DateTimeOffset generated)
    {
        var from = Midnight(scope.From, scope.Zone);
        var until = Midnight(scope.To.AddDays(1), scope.Zone);
        var entries = calls.Where(c => scope.Selected.Contains(c.File.RecordingId) && !c.File.Protected && !c.Hidden && c.File.OriginalPath == null &&
            c.File.Created < until && (c.File.Created >= from || c.File.Created + (c.File.Length ?? TimeSpan.Zero) > from))
            .DistinctBy(c => c.File.RecordingId).ToArray();
        var output = new StringBuilder($"{scope.From:yyyy-MM-dd} 至 {scope.To:yyyy-MM-dd} · {scope.Zone.Id}\n生成时间 {generated:O}\n");
        foreach (var day in Daily(entries, scope)) output.AppendLine($"{day.Date:MM-dd} · {day.Source} · {day.Calls} 次开始 · {RecordingFile.FormatDuration(day.Duration)}");
        foreach (var call in entries)
        {
            output.AppendLine().AppendLine($"{call.File.Created.ToOffset(scope.Zone.GetUtcOffset(call.File.Created)):g} · {call.File.Source} · {call.File.Title ?? call.File.Name}");
            if ((call.Card ?? call.Draft?.Summary) is { } summary) output.AppendLine(summary);
            foreach (var task in call.Tasks) output.AppendLine(task.ToString());
        }
        return output.ToString();
    }
}
