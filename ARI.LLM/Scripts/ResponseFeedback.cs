using ARI.Common;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ARI.LLM;

// Prose only, as the model saw it.
public sealed record FeedbackTurn(string Role, string Author, DateTime Timestamp, string Text);

// Kept so it is trainable later.
[JsonConverter(typeof(JsonStringEnumConverter<Vote>))]
public enum Vote
{
    [JsonStringEnumMemberName("up")] Up,
    [JsonStringEnumMemberName("down")] Down,
}

public sealed record ResponseFeedback
{
    public required string Id { get; init; }

    public required Vote Vote { get; set; }

    // Optional: the vote is recorded on click.
    public string Note { get; set; } = "";

    public string? Excerpt { get; init; }

    public required DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; set; }

    public required string ThreadKey { get; init; }
    public string? ThreadTitle { get; init; }
    public string          Pipeline    { get; init; } = "";

    // So a re-vote updates rather than duplicates.
    public required DateTime ResponseTimestamp { get; init; }

    public required string Response { get; init; }

    public IReadOnlyList<FeedbackTurn> Context { get; init; } = Array.Empty<FeedbackTurn>();
}

public static class FeedbackStore
{
    private static readonly object Lock = new();

    private static readonly JsonSerializerOptions json = new()
    {
        PropertyNamingPolicy    = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition  = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented           = false,
    };

    private static string FilePath => Path.Combine(Paths.Feedback, "responses.jsonl");

    // Unparseable lines are skipped rather than thrown.
    public static List<ResponseFeedback> Load()
    {
        lock (Lock) { return LoadUnlocked(); }
    }

    private static List<ResponseFeedback> LoadUnlocked()
    {
        List<ResponseFeedback> list = new();
        try
        {
            if (!File.Exists(FilePath))
                return list;
            foreach (string line in File.ReadAllLines(FilePath))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    if (JsonSerializer.Deserialize<ResponseFeedback>(line, json) is { } fb)
                        list.Add(fb);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static void SaveUnlocked(List<ResponseFeedback> list)
    {
        Directory.CreateDirectory(Paths.Feedback);
        File.WriteAllLines(FilePath, list.Select(fb => JsonSerializer.Serialize(fb, json)));
    }

    public static ResponseFeedback Save(ResponseFeedback feedback)
    {
        lock (Lock)
        {
            List<ResponseFeedback> all = LoadUnlocked();
            int existing = all.FindIndex(f => f.ThreadKey == feedback.ThreadKey
                                           && f.ResponseTimestamp == feedback.ResponseTimestamp
                                           && f.Excerpt == feedback.Excerpt);

            if (existing < 0)
            {
                Directory.CreateDirectory(Paths.Feedback);
                File.AppendAllText(FilePath, JsonSerializer.Serialize(feedback, json) + Environment.NewLine);
                return feedback;
            }

            // The user is changing their mind, not making a new rating.
            ResponseFeedback merged = feedback with
            {
                Id        = all[existing].Id,
                CreatedAt = all[existing].CreatedAt,
                UpdatedAt = DateTime.Now,
                Note      = string.IsNullOrWhiteSpace(feedback.Note) ? all[existing].Note : feedback.Note,
            };
            all[existing] = merged;
            SaveUnlocked(all);
            return merged;
        }
    }

    // Null leaves that field alone.
    public static ResponseFeedback? Update(string id, Vote? vote, string? note)
    {
        lock (Lock)
        {
            List<ResponseFeedback> all = LoadUnlocked();
            int i = all.FindIndex(f => f.Id == id);
            if (i < 0)
                return null;

            if (vote is { } newVote)
                all[i].Vote = newVote;
            if (note is not null)
                all[i].Note = note;
            all[i].UpdatedAt = DateTime.Now;

            SaveUnlocked(all);
            return all[i];
        }
    }

    public static bool Remove(string id)
    {
        lock (Lock)
        {
            List<ResponseFeedback> all = LoadUnlocked();
            if (all.RemoveAll(f => f.Id == id) == 0)
                return false;
            SaveUnlocked(all);
            return true;
        }
    }

    // A closed thread leaves nothing behind, its ratings included.
    public static void RemoveThread(string threadKey)
    {
        lock (Lock)
        {
            List<ResponseFeedback> all = LoadUnlocked();
            if (all.RemoveAll(f => f.ThreadKey == threadKey) > 0)
                SaveUnlocked(all);
        }
    }

    // So the chat UI can show which responses are already rated.
    public static List<ResponseFeedback> ForThread(string threadKey) =>
        Load().Where(f => f.ThreadKey == threadKey).ToList();
}
