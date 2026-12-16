using CallJot.Plugins;

namespace CallJot.Storage;

internal static class TranscriptRevision
{
    internal static TranscriptVersion Edit(TranscriptVersion original, Guid id, string text, string speaker,
        bool wholeTrack, bool favorite, string note, string? contact)
    {
        text = text.Trim();
        speaker = speaker.Trim();
        note = note.Trim();
        if (text.Length == 0 || speaker.Length > 64 || speaker.Any(char.IsControl) || note.Length > 2048)
            throw new ArgumentException("请检查句子、显示名称和批注。");
        var target = original.Lines.Single(line => line.Id == id);
        var lines = original.Lines.ToArray();
        bool contentChanged = false, changed = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var previous = lines[i];
            bool selected = previous.Id == id;
            if (!selected && (!wholeTrack || previous.Channel != target.Channel || target.Channel == SpeechChannel.Mixed)) continue;
            var updated = previous with { DisplayName = speaker.Length == 0 ? null : speaker };
            if (selected) updated = updated with { Text = text, Favorite = favorite, Annotation = note.Length == 0 ? null : note };
            if (previous == updated) continue;
            changed = true;
            contentChanged |= previous.Text != updated.Text || previous.DisplayName != updated.DisplayName;
            lines[i] = updated;
        }
        if (!changed) return original;
        return Revise(original, lines, contact, "手动编辑", contentChanged);
    }

    internal static TranscriptVersion Revise(TranscriptVersion original, TranscriptLine[] lines, string? contact, string model, bool contentChanged = true)
    {
        string body = contentChanged ? string.Join(Environment.NewLine, lines.Select(line =>
        {
            string time = line.Precision == TimingPrecision.Unknown ? "" : $"[{RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(line.StartMs))}] ";
            string speakerLabel = line.Speaker(contact);
            return time + (line.Precision == TimingPrecision.Chunk ? "约 · " : "") + (speakerLabel.Length == 0 ? "" : speakerLabel + "　") + line.Text;
        })) : original.Text;
        return original with { Id = Guid.NewGuid(), Created = DateTimeOffset.UtcNow, Lines = lines, Text = body,
            Summary = contentChanged ? null : original.Summary, Model = model };
    }
}
