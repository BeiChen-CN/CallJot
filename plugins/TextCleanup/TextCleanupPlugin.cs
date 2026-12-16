using System.Text.RegularExpressions;

namespace CallJot.Plugins;

public sealed class TextCleanupPlugin : ITextProcessor
{
    private static readonly Regex Spaces = new(@"[ \t\u3000]+", RegexOptions.NonBacktracking);
    public Task<IReadOnlyList<TextSegment>> ProcessAsync(IReadOnlyList<TextSegment> input, CancellationToken cancellationToken)
    {
        var output = new TextSegment[input.Count];
        for (int i = 0; i < input.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output[i] = input[i] with { Text = Spaces.Replace(input[i].Text.Trim(), " ") };
        }
        return Task.FromResult<IReadOnlyList<TextSegment>>(output);
    }
}
