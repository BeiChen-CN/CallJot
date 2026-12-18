using CallJot.Detection;
using CallJot.Storage;

namespace CallJot.Settings;

internal sealed class ContactList : List<ContactProfile>, IEquatable<ContactList>
{
    public bool Equals(ContactList? other) => ReferenceEquals(this, other) || other != null && this.SequenceEqual(other);
    public override bool Equals(object? obj) => Equals(obj as ContactList);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var profile in this) hash.Add(profile);
        return hash.ToHashCode();
    }
}

internal sealed record ContactProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Source { get; init; } = "微信";
    public string Account { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public bool AllowRecall { get; init; }
    public string Tags { get; init; } = "";
    public string Note { get; init; } = "";
    public string Avatar { get; init; } = "";
    public string Vocabulary { get; init; } = "";
    public string Template { get; init; } = "";
    public string Folder { get; init; } = "";
    public AudioFormat? Audio { get; init; }
    public VideoFormat? Video { get; init; }
    public override string ToString() => $"{Source} · {Name} · {(Account.Length > 0 ? Account : Id.ToString("N")[..8])}{(Enabled ? "" : " · 已停用")}";

    internal bool Matches(string term) => Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Account.Contains(term, StringComparison.OrdinalIgnoreCase) || Tags.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Note.Contains(term, StringComparison.OrdinalIgnoreCase) || Source.Contains(term, StringComparison.OrdinalIgnoreCase);

    internal static bool Valid(ContactList? profiles)
    {
        if (profiles == null) return false;
        HashSet<Guid> ids = [];
        HashSet<(string, string)> accounts = [];
        foreach (var p in profiles)
        {
            if (p == null || p.Id == Guid.Empty || !ids.Add(p.Id) || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 64 ||
                p.Name.Any(char.IsControl) || p.Source is not ("微信" or "QQ" or "飞书" or "腾讯会议" or "钉钉" or "Discord" or "Teams" or "本地") || p.Account == null ||
                p.Tags is not { Length: <= 256 } || p.Note is not { Length: <= 2048 } || p.Vocabulary is not { Length: <= 512 } ||
                p.Template is not { Length: <= 4096 } || p.Folder == null || p.Avatar == null ||
                p.Folder.Length > 0 && (!Path.IsPathFullyQualified(p.Folder) || NetworkPolicy.IsNetworkPath(p.Folder)) ||
                p.Avatar.Length > 0 && (!Path.IsPathFullyQualified(p.Avatar) || NetworkPolicy.IsNetworkPath(p.Avatar)) ||
                p.Audio.HasValue && !Enum.IsDefined(p.Audio.Value) || p.Video.HasValue && !Enum.IsDefined(p.Video.Value)) return false;
            if (p.Account.Length > 0 && (!accounts.Add((p.Source, p.Account)) || p.Source switch
                { "微信" => !CallSource.Weixin.ValidAccount(p.Account), "QQ" => !CallSource.QQ.ValidAccount(p.Account), _ => true })) return false;
        }
        return true;
    }

    internal static ContactProfile? Resolve(AppSettings settings, CallIdentity id, CallDetails? details) =>
        string.IsNullOrEmpty(details?.ContactId) ? null : settings.Contacts.FirstOrDefault(p => p.Enabled && p.Source == id.Source.Label() && p.Account == details.ContactId);

    internal RecordingOptions Options(RecordingOptions fallback) => fallback with { Audio = Audio ?? fallback.Audio, Video = Video ?? fallback.Video };

    internal static RecordingFile Apply(RecordingFile file, ContactList profiles)
    {
        var match = profiles.FirstOrDefault(p => p.Enabled && p.Id == file.ContactProfileId && p.Source == file.Source);
        return file with { PersonalVocabulary = match?.Vocabulary ?? "", PersonalTemplate = match?.Template ?? "" };
    }
}
