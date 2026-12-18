using System.Globalization;
using System.Text.RegularExpressions;

namespace CallJot.Storage;

internal static partial class CommitmentFacts
{
    private const string DatePattern = @"大后天|今天|明天|后天|(?:本|这|下下|下)?(?:周|星期)[一二三四五六日天]|(?<![0-9])(?:[0-9]{4}年)?[0-9]{1,2}月[0-9]{1,2}[日号]|(?<![0-9])[0-9]{4}[-/][0-9]{1,2}[-/][0-9]{1,2}(?![0-9])";

    [GeneratedRegex(DatePattern, RegexOptions.CultureInvariant)]
    private static partial Regex Dates();

    [GeneratedRegex(@"我会|我来|我负责|我保证|请|截止|务必|需要|记得|必须|最迟|提交|交付|发给|付款|付清", RegexOptions.NonBacktracking)]
    private static partial Regex ActionWords();

    internal static string Deadline(string quote, DateTimeOffset created)
    {
        var match = Dates().Match(quote);
        if (!match.Success || match.NextMatch().Success || created == default) return "";
        const string separators = "。！？；;\n，,";
        int begin = quote.AsSpan(0, match.Index).LastIndexOfAny(separators) + 1;
        int end = quote.AsSpan(match.Index).IndexOfAny(separators);
        var clause = quote.AsSpan(begin, (end < 0 ? quote.Length : match.Index + end) - begin);
        if (!ActionWords().IsMatch(clause) || clause.Contains("不用", StringComparison.Ordinal) ||
            clause.Contains("不需要", StringComparison.Ordinal) || clause.Contains("取消", StringComparison.Ordinal) ||
            clause.Contains("改期", StringComparison.Ordinal) || clause.Contains("或者", StringComparison.Ordinal) ||
            clause.Contains("无需", StringComparison.Ordinal) || clause.Contains("不要", StringComparison.Ordinal)) return "";
        var day = DateOnly.FromDateTime(created.Date);
        string text = match.Value;
        int offset = text switch { "今天" => 0, "明天" => 1, "后天" => 2, "大后天" => 3, _ => -1 };
        if (offset < 0 && (text.Contains('周') || text.Contains("星期", StringComparison.Ordinal)))
        {
            // Bare weekdays can mean either this week or next week.
            int weeks = text[0] switch { '本' or '这' => 0, '下' => text[1] == '下' ? 2 : 1, _ => -1 };
            if (weeks < 0) return "";
            int weekday = Math.Min(6, "一二三四五六日天".IndexOf(text[^1]));
            offset = weeks * 7 + weekday - ((int)day.DayOfWeek + 6) % 7;
            if (offset < 0) return "";
        }
        if (offset >= 0)
        {
            if (day.DayNumber > DateOnly.MaxValue.DayNumber - offset) return "";
            day = day.AddDays(offset);
        }
        else
        {
            string canonical = text.Replace('年', '-').Replace('月', '-').Replace('/', '-').TrimEnd('号', '日');
            if (!DateOnly.TryParseExact(canonical, "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return "";
        }
        return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    internal const string QuantityPattern = @"(?:(?<currency>[$¥￥€])[ \t]*)?(?<number>[+-]?(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?:\.[0-9]+)?)(?:[ \t]*(?<unit>[万亿]?(?:美元|欧元|人民币|元|个|份|件|台)|万|亿|%|天|小时|分钟))?(?![0-9]|[.,][0-9])";

    [GeneratedRegex(DatePattern + @"|(?<id>(?:编号|单号|工单|订单号|合同号|尾号|序号)[：: ]*[A-Za-z0-9]+(?:[-_/][A-Za-z0-9]+)*)|" + QuantityPattern, RegexOptions.CultureInvariant)]
    private static partial Regex Facts();

    internal static bool TryQuantity(Match match, out decimal number, out string unit)
    {
        number = 0;
        unit = match.Groups["unit"].Value;
        string currency = match.Groups["currency"].Value switch { "$" => "美元", "€" => "欧元", "¥" or "￥" => "元", _ => "" };
        decimal scale = unit.StartsWith('万') ? 10000 : unit.StartsWith('亿') ? 100000000 : 1;
        if (scale != 1) unit = unit[1..];
        if (unit == "人民币") unit = "元";
        if (unit.Length == 0) unit = currency;
        if (currency.Length != 0 && currency != unit || !decimal.TryParse(match.Groups["number"].ValueSpan,
            NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number) ||
            Math.Abs(number) > decimal.MaxValue / scale) return false;
        number *= scale;
        return true;
    }

    internal static string Numbers(string quote)
    {
        var values = new List<string>();
        foreach (Match match in Facts().Matches(quote))
        {
            if (match.Groups["id"].Success) { values.Add(match.Value); continue; }
            if (!match.Groups["number"].Success) continue;
            string raw = match.Value.Trim();
            if (!match.Groups["unit"].Success && !match.Groups["currency"].Success) { values.Add(raw); continue; }
            if (!TryQuantity(match, out var number, out var unit)) { values.Add(raw + "（待核对）"); continue; }
            string normalized = (number.ToString("G29", CultureInfo.InvariantCulture) + " " + unit).TrimEnd();
            values.Add(normalized.Replace(" ", "") == raw.Replace(" ", "") ? raw : $"{raw}（{normalized}）");
        }
        return string.Join(" · ", values);
    }
}
