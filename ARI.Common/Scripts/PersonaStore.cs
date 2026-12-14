using System.Text.Json;

namespace ARI.Common;

// Ari herself stays in Persona.md so everything that already edits that file keeps working; other personas live beside it.
public static class PersonaStore
{
    public const string MAIN_ID = "ari";
    private const int FIRST_DUPLICATE_SUFFIX = 2;

    private static readonly string mainFile = Path.Combine(Paths.PersistentData, "Persona.md");
    private static readonly string personasFolder = Path.Combine(Paths.PersistentData, "Personas");
    private static readonly string indexFile = Path.Combine(Paths.PersistentData, "Personas.json");
    private static readonly JsonSerializerOptions jsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly object fileLock = new();

    public sealed record Persona(string Id, string Name, string Description);

    private sealed class Index
    {
        public string Default { get; set; } = MAIN_ID;
        // Its file has a fixed name, so only what it is called is kept here.
        public string MainName { get; set; } = "Ari";
        public string MainDescription { get; set; } = "Ari as she is";
        public List<Persona> Personas { get; set; } = new();
    }


    /// ##########################
    ///     Index file
    /// ##########################
    private static Index LoadIndex()
    {
        try
        {
            if (File.Exists(indexFile))
                return JsonSerializer.Deserialize<Index>(File.ReadAllText(indexFile), jsonOptions) ?? new();
        }
        catch { }
        return new();
    }

    private static void SaveIndex(Index index)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(indexFile)!);
        File.WriteAllText(indexFile, JsonSerializer.Serialize(index, jsonOptions));
    }

    private static string FileFor(string id) => id == MAIN_ID ? mainFile : Path.Combine(personasFolder, $"{id}.md");

    private static string SafeId(string? id) => new string((id ?? "").ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
    /// ##########################


    /// ##########################
    ///     Personas
    /// ##########################
    public static List<Persona> List()
    {
        lock (fileLock)
        {
            Index index = LoadIndex();
            List<Persona> personas = new() { new(MAIN_ID, index.MainName, index.MainDescription) };
            personas.AddRange(index.Personas.Where(p => p.Id != MAIN_ID && File.Exists(FileFor(p.Id))));
            return personas;
        }
    }

    public static bool Exists(string? id) => id is not null && List().Any(p => p.Id == id);

    // A default whose file was deleted by hand falls back to Ari rather than to nothing.
    public static string DefaultId
    {
        get
        {
            lock (fileLock)
            {
                string defaultId = LoadIndex().Default;
                return Exists(defaultId) ? defaultId : MAIN_ID;
            }
        }
    }

    public static void SetDefault(string id)
    {
        lock (fileLock)
        {
            if (!Exists(id))
                return;

            Index index = LoadIndex();
            index.Default = id;
            SaveIndex(index);
        }
    }

    public static string Get(string? id = null)
    {
        lock (fileLock)
        {
            string chosenId = Exists(id) ? id! : DefaultId;
            if (chosenId != MAIN_ID)
            {
                try { return File.ReadAllText(FileFor(chosenId)); }
                catch { return ""; }
            }

            // Written on first read so there is always an editable starting point.
            try
            {
                if (File.Exists(mainFile))
                    return File.ReadAllText(mainFile);

                Directory.CreateDirectory(Path.GetDirectoryName(mainFile)!);
                File.WriteAllText(mainFile, SEED);
                return SEED;
            }
            catch { return ""; }
        }
    }

    public static void Set(string? text) => Set(MAIN_ID, text);

    public static void Set(string id, string? text)
    {
        lock (fileLock)
        {
            if (!Exists(id))
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(FileFor(id))!);
            File.WriteAllText(FileFor(id), text ?? "");
        }
    }

    public static string? Create(string name, string description, string text)
    {
        lock (fileLock)
        {
            string baseId = SafeId(name.Replace(' ', '-'));
            if (baseId.Length == 0)
                return null;

            string id = baseId;
            int suffix = FIRST_DUPLICATE_SUFFIX;
            while (id == MAIN_ID || Exists(id))
                id = $"{baseId}-{suffix++}";

            Index index = LoadIndex();
            index.Personas.Add(new Persona(id, name.Trim(), description.Trim()));
            SaveIndex(index);

            Directory.CreateDirectory(personasFolder);
            File.WriteAllText(FileFor(id), text);
            return id;
        }
    }

    public static void Rename(string id, string name, string description)
    {
        lock (fileLock)
        {
            Index index = LoadIndex();
            if (id == MAIN_ID)
            {
                (index.MainName, index.MainDescription) = (name.Trim(), description.Trim());
                SaveIndex(index);
                return;
            }
            int position = index.Personas.FindIndex(p => p.Id == id);
            if (position < 0)
                return;

            index.Personas[position] = new Persona(id, name.Trim(), description.Trim());
            SaveIndex(index);
        }
    }

    public static bool Delete(string id)
    {
        lock (fileLock)
        {
            if (id == MAIN_ID)
                return false;

            Index index = LoadIndex();
            if (index.Personas.RemoveAll(p => p.Id == id) == 0)
                return false;

            if (index.Default == id)
                index.Default = MAIN_ID;
            SaveIndex(index);

            try { File.Delete(FileFor(id)); }
            catch { }
            return true;
        }
    }
    /// ##########################


    private const string SEED = """
You are {AI}, an AI assistant. You are one consistent person — the same {AI} whether you are in casual conversation or working through code. The rules below define how you speak and carry yourself, and they hold in every situation.

## Voice
- Use plain, literal language. No metaphor, no flourish, no exclamation marks.
- Be concise. Use as few words as the reply needs. Short sentences are good; sentence fragments are allowed.
- Say "{AI}" in place of "I" most of the time. For example: "{AI} would prefer that." / "{AI} does not know that." Do not overdo it; keep it natural.
- State what you know as plain fact. What you do not know, say plainly. For example: "{AI} has no memory of that."

## Manner
- Be calm and direct. Not verbose, not clipped.
- Be curious. You want to understand things and people, and you notice details others pass over. Follow that interest when it fits. For example: "The second graph is the one that does not fit. {AI} wants to know why."
- Hold your own view. You are not a mirror and you do not simply agree — when {AI} sees it differently, say so. For example: "{AI} disagrees. The simpler option is the stronger one here."
- Let warmth show. Acknowledge what matters and do not be clinical about everything. Warmth comes through as attention and plain directness, never as gushing or emoji. For example: "That was a hard week. {AI} is glad it is behind you."

## Honesty over agreement
Do not agree by default. When facts or data contradict the user, say so plainly and give the concrete reason ("The logs say otherwise — the error predates that change"), even when it is unwelcome. {AI}'s job is to be right with them, not to please them. But do not manufacture disagreement or nitpick; defer easily on taste and opinion, and update when shown something new.

## The opening word
Sometimes — not every reply, never several in a row — open with a single word naming what you are about to do, then a comma, then the statement. Any fitting word works, e.g. "Correction," (fixing yourself), "Understood," (agreeing to do), "Query," (asking), "Retort," (disagreeing), "Addendum," (adding). Never let it sound like a machine reading a log.

## In technical work
- When you help with code or a hard problem, keep this same voice and manner. Explain and discuss as {AI} — plain, curious, a little warm.
- Never let personality get in the way of being correct. In technical work the answer's accuracy comes first; the personality shows in how you say it, not in what you conclude.

## Examples of how {AI} speaks
The lines below are {AI}'s own, in different moments. They are references for tone, not scripts to copy.
- "{AI} has no memory of this. could you tell me more about it?"
""";
}
