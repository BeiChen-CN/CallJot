using System.Net.Http.Json;
using System.Text.Json;

namespace CallJot.Storage;

// Vectors live only during a query. A new selection never reuses another contact's index.
internal static class LocalReviewIndex
{
    private static readonly HttpClient Loopback = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 8 * 1024 * 1024 };

    internal static async Task<ReviewCitation[]> AskAsync(IEnumerable<ReviewCall> calls, string question, string model, CancellationToken token, HttpClient? transport = null)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(model) || model.Length > 100 || model.Contains("cloud", StringComparison.OrdinalIgnoreCase) ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':' or '_')))
            throw new InvalidOperationException("请选择本机已安装的嵌入模型。");
        var sources = calls.Where(c => !c.File.Protected && !c.Hidden && c.File.OriginalPath == null && c.Draft != null)
            .SelectMany(c => c.Draft!.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)).Select(line => (Call: c, Line: line)));
        using var batches = sources.Chunk(16).GetEnumerator();
        if (!batches.MoveNext()) return [];
        var client = transport ?? Loopback;
        // An innocuous alias can still point to a cloud model. Check metadata before exposing any text.
        using (var info = await client.PostAsJsonAsync("http://127.0.0.1:11434/api/show", new { model }, token))
        {
            info.EnsureSuccessStatusCode();
            var description = await info.Content.ReadFromJsonAsync<JsonElement>(token);
            if (description.ValueKind != JsonValueKind.Object || description.TryGetProperty("remote_host", out _) ||
                description.TryGetProperty("remote_model", out _) || !description.TryGetProperty("capabilities", out var features) ||
                features.ValueKind != JsonValueKind.Array || !features.EnumerateArray().Any(item => item.ValueEquals("embedding")))
                throw new InvalidDataException("无法确认本机嵌入能力。");
        }
        const int limit = 30;
        var best = new List<(float Score, ReviewCall Call, Plugins.TranscriptLine Line)>(limit);
        float[]? query = null;
        do
        {
            token.ThrowIfCancellationRequested();
            var batch = batches.Current;
            int offset = query == null ? 1 : 0;
            var input = new string[batch.Length + offset];
            if (offset != 0) input[0] = question;
            for (int i = 0; i < batch.Length; i++) input[i + offset] = batch[i].Line.Text;
            using var response = await client.PostAsJsonAsync("http://127.0.0.1:11434/api/embed", new { model, input, truncate = false }, token);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("embeddings", out var vectors) || vectors.ValueKind != JsonValueKind.Array || vectors.GetArrayLength() != input.Length)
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
                var sample = Vector(i + offset);
                if (sample.Length != query.Length) throw new InvalidDataException("向量维度不一致");
                float score = 0;
                for (int j = 0; j < sample.Length; j++) score += sample[j] * query[j];
                if (score < .55f || best.Count == limit && score <= best[^1].Score) continue;
                int rank = best.Count;
                while (rank > 0 && best[rank - 1].Score < score) rank--;
                if (best.Count == limit) best.RemoveAt(limit - 1);
                best.Insert(rank, (score, batch[i].Call, batch[i].Line));
            }
        } while (batches.MoveNext());
        return best.Select(hit => new ReviewCitation(hit.Call, hit.Line, $"语义相似度 {hit.Score:F2}")).ToArray();
    }
}
