using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CallJot.Storage;

// Vectors are cached locally in SQLite per (version_id, line_id, model, text_hash) with ON DELETE CASCADE.
// Every query strictly filters protected, hidden, recycled, or private-sealed calls before reading any vector.
internal static class LocalReviewIndex
{
    private static readonly HttpClient Loopback = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 8 * 1024 * 1024 };

    internal static string TextHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    internal static int VectorCount(LibraryDatabase database, string? model = null)
    {
        lock (database.Gate)
        {
            using var db = database.Open();
            using var cmd = db.CreateCommand();
            if (string.IsNullOrWhiteSpace(model))
                cmd.CommandText = "SELECT COUNT(*) FROM review_vectors";
            else
            {
                cmd.CommandText = "SELECT COUNT(*) FROM review_vectors WHERE model=@p0";
                cmd.Parameters.AddWithValue("@p0", model);
            }
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    internal static int ClearVectors(LibraryDatabase database, string? model = null)
    {
        lock (database.Gate)
        {
            using var db = database.Open();
            using var cmd = db.CreateCommand();
            if (string.IsNullOrWhiteSpace(model))
                cmd.CommandText = "DELETE FROM review_vectors";
            else
            {
                cmd.CommandText = "DELETE FROM review_vectors WHERE model=@p0";
                cmd.Parameters.AddWithValue("@p0", model);
            }
            return cmd.ExecuteNonQuery();
        }
    }

    private static float[]? ReadCachedVector(LibraryDatabase database, Guid versionId, Guid lineId, string model, string textHash)
    {
        lock (database.Gate)
        {
            using var db = database.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT text_hash, vector FROM review_vectors WHERE version_id=@p0 AND line_id=@p1 AND model=@p2";
            cmd.Parameters.AddWithValue("@p0", versionId.ToString("N"));
            cmd.Parameters.AddWithValue("@p1", lineId.ToString("N"));
            cmd.Parameters.AddWithValue("@p2", model);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || reader.GetString(0) != textHash) return null;
            var raw = (byte[])reader[1];
            if (raw.Length is 0 || raw.Length % sizeof(float) != 0 || raw.Length / sizeof(float) > 32768) return null;
            var vec = new float[raw.Length / sizeof(float)];
            Buffer.BlockCopy(raw, 0, vec, 0, raw.Length);
            return vec;
        }
    }

    private static void SaveCachedVectors(LibraryDatabase database, string model, IReadOnlyList<(Guid VersionId, Guid LineId, string TextHash, float[] Vector)> entries)
    {
        if (entries.Count == 0) return;
        lock (database.Gate)
        {
            using var db = database.Open();
            using var tx = db.BeginTransaction();
            foreach (var item in entries)
            {
                var bytes = new byte[item.Vector.Length * sizeof(float)];
                Buffer.BlockCopy(item.Vector, 0, bytes, 0, bytes.Length);
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR REPLACE INTO review_vectors(version_id,line_id,model,text_hash,vector) VALUES(@p0,@p1,@p2,@p3,@p4)";
                cmd.Parameters.AddWithValue("@p0", item.VersionId.ToString("N"));
                cmd.Parameters.AddWithValue("@p1", item.LineId.ToString("N"));
                cmd.Parameters.AddWithValue("@p2", model);
                cmd.Parameters.AddWithValue("@p3", item.TextHash);
                cmd.Parameters.AddWithValue("@p4", bytes);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private static HashSet<string> PurgeUnauthorizedVectors(LibraryDatabase database)
    {
        lock (database.Gate)
        {
            using var db = database.Open();
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var query = db.CreateCommand())
            {
                query.CommandText = """
                    SELECT m.id FROM media m
                    LEFT JOIN protected_calls p ON p.id = m.recording_id
                    WHERE p.id IS NOT NULL OR m.original_path IS NOT NULL
                    """;
                using var reader = query.ExecuteReader();
                while (reader.Read()) blocked.Add(reader.GetString(0));
            }
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                DELETE FROM review_vectors WHERE version_id IN (
                    SELECT v.id FROM transcript_versions v
                    LEFT JOIN protected_calls p ON p.id = v.recording_id
                    LEFT JOIN media m ON m.id = v.media_id
                    WHERE p.id IS NOT NULL OR m.id IS NULL OR m.original_path IS NOT NULL
                )
                """;
            cmd.ExecuteNonQuery();
            return blocked;
        }
    }

    internal static async Task<ReviewCitation[]> AskAsync(IEnumerable<ReviewCall> calls, string question, string model, CancellationToken token,
        HttpClient? transport = null, LibraryDatabase? database = null)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(model) || model.Length > 100 || model.Contains("cloud", StringComparison.OrdinalIgnoreCase) ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':' or '_')))
            throw new InvalidOperationException("请选择本机已安装的嵌入模型。");
        var blocked = database == null ? null : PurgeUnauthorizedVectors(database);
        var sources = calls.Where(c => !c.File.Protected && !c.Hidden && c.File.OriginalPath == null && c.Draft != null &&
                (blocked == null || !blocked.Contains(c.File.MediaId.ToString("N"))))
            .SelectMany(c => c.Draft!.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Text))
                .Select(line => (Call: c, Line: line, Hash: TextHash(line.Text))))
            .ToArray();
        if (sources.Length == 0) return [];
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
        var cached = new List<(ReviewCall Call, Plugins.TranscriptLine Line, float[] Vector)>();
        var pending = new List<(ReviewCall Call, Plugins.TranscriptLine Line, string Hash)>();
        foreach (var src in sources)
        {
            var hit = database == null ? null : ReadCachedVector(database, src.Call.Draft!.Id, src.Line.Id, model, src.Hash);
            if (hit != null) cached.Add((src.Call, src.Line, hit));
            else pending.Add(src);
        }

        static float[] Normalize(JsonElement element)
        {
            var vector = element.Deserialize<float[]>() ?? throw new InvalidDataException("缺少向量");
            double norm = Math.Sqrt(vector.Sum(n => (double)n * n));
            if (vector.Length is 0 or > 32768 || !double.IsFinite(norm) || norm == 0) throw new InvalidDataException("向量无法归一化");
            for (int i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
            return vector;
        }

        void Rank(ReviewCall call, Plugins.TranscriptLine line, float[] sample)
        {
            if (sample.Length != query!.Length) throw new InvalidDataException("向量维度不一致");
            float score = 0;
            for (int j = 0; j < sample.Length; j++) score += sample[j] * query[j];
            if (score < .55f || best.Count == limit && score <= best[^1].Score) return;
            int rank = best.Count;
            while (rank > 0 && best[rank - 1].Score < score) rank--;
            if (best.Count == limit) best.RemoveAt(limit - 1);
            best.Insert(rank, (score, call, line));
        }

        if (pending.Count == 0)
        {
            using var qResp = await client.PostAsJsonAsync("http://127.0.0.1:11434/api/embed", new { model, input = new[] { question }, truncate = false }, token);
            qResp.EnsureSuccessStatusCode();
            var qData = await qResp.Content.ReadFromJsonAsync<JsonElement>(token);
            if (qData.ValueKind != JsonValueKind.Object || !qData.TryGetProperty("embeddings", out var qVecs) || qVecs.ValueKind != JsonValueKind.Array || qVecs.GetArrayLength() != 1)
                throw new InvalidDataException("嵌入结果不完整");
            query = Normalize(qVecs[0]);
            foreach (var item in cached) Rank(item.Call, item.Line, item.Vector);
        }
        else
        {
            var toStore = new List<(Guid VersionId, Guid LineId, string TextHash, float[] Vector)>();
            foreach (var batch in pending.Chunk(16))
            {
                token.ThrowIfCancellationRequested();
                int offset = query == null ? 1 : 0;
                var input = new string[batch.Length + offset];
                if (offset != 0) input[0] = question;
                for (int i = 0; i < batch.Length; i++) input[i + offset] = batch[i].Line.Text;
                using var response = await client.PostAsJsonAsync("http://127.0.0.1:11434/api/embed", new { model, input, truncate = false }, token);
                response.EnsureSuccessStatusCode();
                var data = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("embeddings", out var vectors) || vectors.ValueKind != JsonValueKind.Array || vectors.GetArrayLength() != input.Length)
                    throw new InvalidDataException("嵌入结果不完整");
                query ??= Normalize(vectors[0]);
                for (int i = 0; i < batch.Length; i++)
                {
                    var sample = Normalize(vectors[i + offset]);
                    Rank(batch[i].Call, batch[i].Line, sample);
                    if (database != null) toStore.Add((batch[i].Call.Draft!.Id, batch[i].Line.Id, batch[i].Hash, sample));
                }
            }
            if (database != null) SaveCachedVectors(database, model, toStore);
            foreach (var item in cached) Rank(item.Call, item.Line, item.Vector);
        }
        return best.Select(hit => new ReviewCitation(hit.Call, hit.Line, $"语义相似度 {hit.Score:F2}")).ToArray();
    }
}
