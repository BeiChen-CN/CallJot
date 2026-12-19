using System.Text.Json.Serialization;
using CallJot.Detection;

namespace CallJot.Settings;

internal sealed record IgnoreRule([property: JsonRequired] CallSource Source, string ContactId, string Label)
{
    internal bool IsValid => Source.ValidAccount(ContactId) &&
        Label is { Length: > 0 and <= 64 } && Label.Trim() == Label && !Label.Any(char.IsControl);

    internal bool Overlaps(CallSource source, string id, string name) =>
        Source == source && (ContactId == id || Label == name);

    public override string ToString() => $"IgnoreRule ({Source})";
}

internal sealed record SourceSettings
{
    public bool Weixin { get; init; } = true;
    public bool QQ { get; init; }
    public bool TencentMeeting { get; init; }
    public bool Feishu { get; init; }
    public bool DingTalk { get; init; }
    public bool Discord { get; init; }
    public bool Teams { get; init; }
    internal bool AnyEnabled => Weixin || QQ || TencentMeeting || Feishu || DingTalk || Discord || Teams;
    public IgnoreRule[] Rules { get; init; } = [];

    public bool Equals(SourceSettings? other) => ReferenceEquals(this, other) ||
        other != null && Weixin == other.Weixin && QQ == other.QQ && TencentMeeting == other.TencentMeeting &&
        Feishu == other.Feishu && DingTalk == other.DingTalk && Discord == other.Discord && Teams == other.Teams && Rules.AsSpan().SequenceEqual(other.Rules);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Weixin);
        hash.Add(QQ);
        hash.Add(TencentMeeting);
        hash.Add(Feishu);
        hash.Add(DingTalk);
        hash.Add(Discord);
        hash.Add(Teams);
        foreach (var rule in Rules) hash.Add(rule);
        return hash.ToHashCode();
    }

    private static readonly CallSource[] Sources = Enum.GetValues<CallSource>();
    internal string Labels => string.Join("、", Sources.Where(Enabled).Select(source => source.Label()));
    internal string DisplayLabels(bool english) => string.Join(english ? ", " : "、", Sources.Where(Enabled).Select(source => source.DisplayName(english)));

    internal CallSource? MatchImage(string image)
    {
        foreach (var source in Sources)
            if (Enabled(source) && image.Equals(source.Image(), StringComparison.OrdinalIgnoreCase)) return source;
        return null;
    }

    internal bool Enabled(CallSource source) => source switch
    {
        CallSource.Weixin => Weixin,
        CallSource.QQ => QQ,
        CallSource.TencentMeeting => TencentMeeting,
        CallSource.Feishu => Feishu,
        CallSource.DingTalk => DingTalk,
        CallSource.Discord => Discord,
        CallSource.Teams => Teams,
        _ => false
    };

    internal bool IsValid
    {
        get
        {
            if (Rules == null) return false;
            if (Rules.Length == 0) return true;
            HashSet<(CallSource, string)> ids = [], names = [];
            foreach (var rule in Rules)
                if (rule is not { IsValid: true } || !ids.Add((rule.Source, rule.ContactId)) || !names.Add((rule.Source, rule.Label)))
                    return false;
            return true;
        }
    }

    internal bool Ignore(CallSource source, CallDetails? details)
    {
        if (!Enabled(source) || Rules is not { Length: > 0 } || details is not { ContactId: { } id, Contact: { } name })
            return false;

        // A nickname can veto a stale or ambiguous match, never establish identity.
        bool matched = false;
        foreach (var rule in Rules)
        {
            if (rule == null) return false;
            if (!rule.Overlaps(source, id, name)) continue;
            if (matched || rule.ContactId != id || rule.Label != name || !rule.IsValid) return false;
            matched = true;
        }
        return matched;
    }
}
