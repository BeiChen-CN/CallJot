using System.Net.Http.Json;
using System.Text.Json;
using CallJot.Settings;

namespace CallJot.Storage;

// Vectors live only during a query. A new selection never reuses another contact's index.
internal static class LocalReviewIndex
{
    private static readonly HttpClient Loopback = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 8 * 1024 * 1024 };

    internal static async Task<ReviewCitation[]> AskAsync(IEnumerable<ReviewCall> calls, string question, string model, CancellationToken token, HttpClient? transport = null)
    {
        using var access = NetworkPolicy.Begin(token);
        if (string.IsNullOrWhiteSpace(model) || model.Length > 100 || model.Contains("cloud", StringComparison.OrdinalIgnoreCase) ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':' or '_')))
            throw new InvalidOperationException("请选择本机已安装的嵌入模型。");
        var sources = calls.Where(c => !c.File.Protected && !c.Hidden && c.File.OriginalPath == null && c.Draft != null)
            .SelectMany(c => c.Draft!.Lines.Select(line => new ReviewCitation(c, line, ""))).ToArray();
        if (sources.Length == 0) return [];
        var best = new List<(float Score, ReviewCitation Hit)>();
        float[]? query = null;
        foreach (var batch in sources.Chunk(16))
        {
            access.Token.ThrowIfCancellationRequested();
            string[] input = batch.Select(c => c.Line.Text).ToArray();
            bool first = query == null;
            if (first) input = [question, .. input];
            using var response = await (transport ?? Loopback).PostAsJsonAsync("http://127.0.0.1:11434/api/embed", new { model, input, truncate = false }, access.Token);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(access.Token);
            if (!data.TryGetProperty("embeddings", out var vectors) || vectors.ValueKind != JsonValueKind.Array || vectors.GetArrayLength() != input.Length)
                throw new InvalidDataException("嵌入结果不完整");
            float[] Vector(int index)
            {
                var vector = vectors[index].Deserialize<float[]>() ?? throw new InvalidDataException("缺少向量");
                double norm = Math.Sqrt(vector.Sum(n => (double)n * n));
                if (vector.Length is 0 or > 32768 || !double.IsFinite(norm) || norm == 0) throw new InvalidDataException("向量无法归一化");
                for (int i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
                return vector;
            }
            query ??= Vector(0);
            for (int i = 0; i < batch.Length; i++)
            {
                var sample = Vector(i + (first ? 1 : 0));
                if (sample.Length != query.Length) throw new InvalidDataException("向量维度不一致");
                float score = 0;
                for (int j = 0; j < sample.Length; j++) score += sample[j] * query[j];
                if (score >= .55f) best.Add((score, batch[i] with { Detail = $"语义相似度 {score:F2}" }));
            }
        }
        return best.OrderByDescending(c => c.Score).Take(30).Select(c => c.Hit).ToArray();
    }
}
