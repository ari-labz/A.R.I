using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ARI.BrainVault;

// Keyword search misses a note that says the same thing in other words ("my car" vs "the Fiesta").
// Each note gets a meaning vector from a small embedding model; a message finds the notes nearest in meaning.
// The vectors are derived data, kept beside the index and rebuilt from the notes whenever they change.
public static class NoteVectors
{
    private const int NOTE_CHARS = 1500;
    private const int BATCH = 16;
    private const string CONVERSATIONS_FOLDER = "Conversations/";

    // Set once the embedding model is running; null turns meaning search off.
    public static Func<IReadOnlyList<string>, CancellationToken, Task<float[][]?>>? Embed { get; set; }

    // Qwen3-Embedding ranks better when a query says what it's looking for; notes go in plain.
    private const string QUERY_INSTRUCTION = "Instruct: Given a message from a conversation, retrieve the personal notes that are relevant to it\nQuery:";

    private static readonly SemaphoreSlim gate = new(1, 1);
    private static Dictionary<string, (string Hash, float[] Vector)> vectors = new(StringComparer.OrdinalIgnoreCase);
    private static string? loadedFrom;
    private static readonly object vecLock = new();

    private static string DbPath => Path.Combine(Brain.VaultRoot, ".ari", "vectors.db");

    public static int Count => vectors.Count;

    // Embeds only notes that are new or changed since last time, and forgets deleted ones.
    public static async Task<int> RefreshAsync(CancellationToken ct = default)
    {
        if (Embed is null || string.IsNullOrEmpty(Brain.VaultRoot))
            return 0;
        await gate.WaitAsync(ct);
        try
        {
            LoadIfNeeded();
            List<(string Name, string Text, string Hash)> current = new();
            foreach (Note note in Brain.AllNotes())
            {
                // Daily conversation logs touch everything, so they crowded out the note actually about the subject.
                if (note.Name.StartsWith(CONVERSATIONS_FOLDER, StringComparison.OrdinalIgnoreCase))
                    continue;
                string text;
                try { text = TextFor(note); }
                catch (IOException) { continue; }
                current.Add((note.Name, text, HashOf(text)));
            }

            List<(string Name, string Text, string Hash)> stale;
            List<string> gone;
            HashSet<string> live = current.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            lock (vecLock)
            {
                stale = current.Where(c => !vectors.TryGetValue(c.Name, out var have) || have.Hash != c.Hash).ToList();
                gone = vectors.Keys.Where(k => !live.Contains(k)).ToList();
            }

            int done = 0;
            for (int i = 0; i < stale.Count; i += BATCH)
            {
                List<(string Name, string Text, string Hash)> batch = stale.Skip(i).Take(BATCH).ToList();
                float[][]? embedded = await Embed(batch.Select(b => b.Text).ToList(), ct);
                if (embedded is null || embedded.Length != batch.Count)
                    break;
                List<(string, string, float[])> rows = batch.Select((b, j) => (b.Name, b.Hash, Normalise(embedded[j]))).ToList();
                lock (vecLock)
                    foreach ((string name, string hash, float[] vector) in rows)
                        vectors[name] = (hash, vector);
                Save(rows);
                done += batch.Count;
            }
            lock (vecLock)
                foreach (string name in gone)
                    vectors.Remove(name);
            Remove(gone);
            return done;
        }
        finally { gate.Release(); }
    }

    // The notes closest in meaning to the text, best first, above a floor that keeps loose matches out.
    public static async Task<List<(Note Note, double Similarity)>> NearestAsync(string text, int limit, double floor, CancellationToken ct = default) =>
        await EmbedQueryAsync(text, ct) is { } query ? Nearest(query, limit, floor) : new();

    // A message as a search, ready for Nearest and Similarity; null when meaning search is off or failed.
    public static async Task<float[]?> EmbedQueryAsync(string text, CancellationToken ct = default)
    {
        if (Embed is null || string.IsNullOrWhiteSpace(text))
            return null;
        float[][]? q = await Embed(new[] { $"{QUERY_INSTRUCTION}{text.Trim()}" }, ct);
        return q is { Length: 1 } ? Normalise(q[0]) : null;
    }

    // Text as something to be found (the way notes are embedded).
    public static async Task<float[][]?> EmbedPlainAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        if (Embed is null || texts.Count == 0)
            return null;
        float[][]? v = await Embed(texts, ct);
        return v is { } got && got.Length == texts.Count ? got.Select(Normalise).ToArray() : null;
    }

    public static double Similarity(float[] a, float[] b) => a.Length == b.Length ? Dot(a, b) : 0;

    public static List<(Note Note, double Similarity)> Nearest(float[] query, int limit, double floor)
    {
        LoadIfNeeded();
        if (Count == 0)
            return new();

        List<(string Name, double Sim)> scored;
        lock (vecLock)
            scored = vectors
                .Where(v => v.Value.Vector.Length == query.Length)
                .Select(v => (v.Key, (double)Dot(query, v.Value.Vector)))
                .Where(s => s.Item2 >= floor)
                .OrderByDescending(s => s.Item2)
                .Take(limit)
                .ToList();

        List<(Note, double)> hits = new();
        foreach ((string name, double sim) in scored)
            if (Brain.GetNote(name) is { } note)
                hits.Add((note, sim));
        return hits;
    }

    private static string TextFor(Note note)
    {
        string body = note.Content.Trim();
        if (body.Length > NOTE_CHARS)
            body = body[..NOTE_CHARS];
        string aliases = note.Aliases.Count > 0 ? $"\nAlso called: {string.Join(", ", note.Aliases)}" : "";
        return $"{note.Title}{aliases}\n{body}";
    }

    private static string HashOf(string text) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)));

    private static float[] Normalise(float[] v)
    {
        double sum = 0;
        foreach (float x in v)
            sum += x * x;
        float len = (float)Math.Sqrt(sum);
        if (len == 0)
            return v;
        float[] n = new float[v.Length];
        for (int i = 0; i < v.Length; i++)
            n[i] = v[i] / len;
        return n;
    }

    private static float Dot(float[] a, float[] b)
    {
        float s = 0;
        for (int i = 0; i < a.Length; i++)
            s += a[i] * b[i];
        return s;
    }

    /// ##########################
    ///     Storage
    /// ##########################
    // A DevMode switch changes the vault, so the vectors follow it.
    private static void LoadIfNeeded()
    {
        string path = DbPath;
        if (loadedFrom == path)
            return;
        Dictionary<string, (string, float[])> loaded = new(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (SqliteConnection c = Open(path))
        {
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "SELECT name, hash, vec FROM vectors";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                byte[] blob = (byte[])r["vec"];
                float[] v = new float[blob.Length / sizeof(float)];
                Buffer.BlockCopy(blob, 0, v, 0, blob.Length);
                loaded[r.GetString(0)] = (r.GetString(1), v);
            }
        }
        lock (vecLock)
        {
            vectors = loaded;
            loadedFrom = path;
        }
    }

    private static SqliteConnection Open(string path)
    {
        SqliteConnection c = new($"Data Source={path}");
        c.Open();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS vectors (name TEXT PRIMARY KEY, hash TEXT NOT NULL, vec BLOB NOT NULL)";
        cmd.ExecuteNonQuery();
        return c;
    }

    private static void Save(IEnumerable<(string Name, string Hash, float[] Vector)> rows)
    {
        using SqliteConnection c = Open(DbPath);
        using SqliteTransaction tx = c.BeginTransaction();
        foreach ((string name, string hash, float[] vector) in rows)
        {
            byte[] blob = new byte[vector.Length * sizeof(float)];
            Buffer.BlockCopy(vector, 0, blob, 0, blob.Length);
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO vectors (name, hash, vec) VALUES ($n, $h, $v)";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$h", hash);
            cmd.Parameters.AddWithValue("$v", blob);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void Remove(IReadOnlyList<string> names)
    {
        if (names.Count == 0)
            return;
        using SqliteConnection c = Open(DbPath);
        foreach (string name in names)
        {
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM vectors WHERE name = $n";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.ExecuteNonQuery();
        }
    }
}
