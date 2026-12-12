using System.Text.RegularExpressions;

namespace ARI.BrainVault;

// The parts of the brain's shape that need no judgement, done by code so they are exact every time: Engram decides where facts belong, this keeps the links honest.
public static class BrainShape
{
    // Small enough to read in one go; past this Engram reworks the note.
    public const int MAX_WORDS = 300;

    private static readonly Regex groupsLine = new(@"(?m)^\*\*Groups:\*\*(.*)$", RegexOptions.Compiled);
    private static readonly Regex membersLine = new(@"(?m)^\*\*Members:\*\*.*$\n?", RegexOptions.Compiled);
    private static readonly HashSet<string> commonTitles = new(StringComparer.OrdinalIgnoreCase)
        { "home", "work", "family", "friends", "server", "hub", "notes", "ideas", "projects", "people", "places", "events", "topics", "themes", "relationships", "conversations", "health" };
    private static readonly Regex linkPattern = new(@"\[\[([^\]|#]+?)(#[^\]|]*)?(\|[^\]]*)?\]\]", RegexOptions.Compiled);

    // Logs record time, not subjects, so they are never made into topics or auto-linked to.
    private static bool IsLog(string path) => path.StartsWith("Conversations/", StringComparison.OrdinalIgnoreCase) || path.Equals("Conversations", StringComparison.OrdinalIgnoreCase);

    private static string WithoutExtension(string path) => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? path[..^".md".Length] : path;

    private static string Normalise(string text) => Regex.Replace(text.ToLowerInvariant(), @"[^a-z0-9]+", "");

    private static IEnumerable<(string Relative, string File)> VaultFiles() =>
        Directory.EnumerateFiles(Brain.VaultRoot, "*.md", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(Brain.VaultRoot, f).Replace(Path.DirectorySeparatorChar, '/'), f))
            .Where(x => !x.Item1.Split('/').Any(s => s.StartsWith('.')));

    private static (string Head, string Body) SplitFrontmatter(string text)
    {
        Match match = Regex.Match(text, @"^---\n.*?\n---\n?", RegexOptions.Singleline);
        return match.Success ? (text[..match.Length], text[match.Length..]) : ("", text);
    }

    // A dead link is kept because it shows what the brain is missing; one named from two or more notes becomes a topic for Engram to fill in.
    public static (int Repointed, int Created) GrowPendingLinks()
    {
        Dictionary<string, string> titleByNormalised = new();
        HashSet<string> known = new(StringComparer.OrdinalIgnoreCase);
        foreach (string title in Database.AllTitles())
        {
            known.Add(title);
            titleByNormalised.TryAdd(Normalise(title), title);
        }
        foreach ((string title, string alias) in Database.AliasPairs())
        {
            known.Add(alias);
            titleByNormalised.TryAdd(Normalise(alias), title);
        }
        foreach (string path in Database.AllPaths())
        {
            known.Add(path);
            known.Add(WithoutExtension(path));
        }

        int repointed = 0;
        Dictionary<string, HashSet<string>> pending = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string rel, string file) in VaultFiles())
        {
            string text = File.ReadAllText(file);
            string self = Path.GetFileNameWithoutExtension(rel);
            string updated = linkPattern.Replace(text, m =>
            {
                string target = m.Groups[1].Value.Trim();
                if (known.Contains(target) || Brain.IsImageTarget(target))
                    return m.Value;
                if (titleByNormalised.TryGetValue(Normalise(target), out string? real) && !real.Equals(self, StringComparison.OrdinalIgnoreCase))
                {
                    repointed++;
                    string shown = m.Groups[3].Success ? m.Groups[3].Value : (target == real ? "" : "|" + target);
                    return $"[[{real}{m.Groups[2].Value}{shown}]]";
                }
                (pending.TryGetValue(target, out HashSet<string>? from) ? from : pending[target] = new(StringComparer.OrdinalIgnoreCase)).Add(self);
                return m.Value;
            });
            if (updated != text)
                Replace(file, updated);
        }

        int created = 0;
        foreach ((string target, HashSet<string> from) in pending)
        {
            if (from.Count < 2 || target.Contains('/') || Normalise(target).Length < 2)
                continue;
            if (Brain.GetNote(target) is not null)
                continue;
            // A short name for a note that already exists under a fuller one ("Mac Studio" for "Mac Studio M1 Ultra") is that note.
            if (BrainNames.LongerFormOf(target) is { } fuller && Brain.GetNote(fuller) is { } fullNote)
            {
                Brain.EditNote(fullNote.Name, fullNote.Content, fullNote.Aliases.Append(target).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                repointed += Brain.RepointReferences(target, fullNote.Title).Count;
                continue;
            }
            string body = $"# {target}\n\n**Mentioned in:** {string.Join(", ", from.OrderBy(x => x).Select(x => $"[[{x}]]"))}\n";
            Note.Write($"Topics/{Brain.PathFor(target)}", body, Array.Empty<string>(), null, type: "topic");
            created++;
        }
        if (created > 0 || repointed > 0)
            Brain.Index();
        return (repointed, created);
    }


    private static readonly Regex stubBody = new(@"^\s*(#[^\n]*\n+)?\*\*Mentioned in:\*\*[^\n]*\s*$", RegexOptions.Compiled);

    // Stubs made before the check above existed: each one that only lists mentions and has a fuller note is folded into it.
    public static int FoldStubs()
    {
        int folded = 0;
        foreach (Note stub in Database.AllNotes().ToList())
        {
            if (IsLog(stub.Path) || !stubBody.IsMatch(stub.Content))
                continue;
            try
            {
                if (BrainNames.LongerFormOf(stub.Title) is { } fuller && Brain.MergeNotes(stub.Name, fuller))
                    folded++;
            }
            catch (InvalidOperationException) { }
        }
        return folded;
    }

    public static int FileByType()
    {
        int moved = 0;
        foreach (Note note in Database.AllNotes().ToList())
            if (!IsLog(note.Path) && Brain.FileByType(note.Name))
                moved++;
        return moved;
    }

    // So what the text says connects the graph.
    public static int AutoLink()
    {
        List<(string Needle, string Title)> names = new();
        foreach (string path in Database.AllPaths().Select(WithoutExtension))
        {
            if (IsLog(path) || path.StartsWith("Themes/", StringComparison.OrdinalIgnoreCase))
                continue;
            string title = path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;
            if (Usable(title))
                names.Add((title, title));
        }
        foreach ((string title, string alias) in Database.AliasPairs())
            if (Usable(alias))
                names.Add((alias, title));
        // Longest first, so "Mac Studio" wins over "Mac".
        names = names.OrderByDescending(n => n.Needle.Length).ToList();

        int changed = 0;
        // Day logs link only the few main subjects their entry names; linking every passing mention there pulls everything into one clump.
        foreach ((string rel, string file) in VaultFiles().Where(f => !IsLog(f.Relative)))
        {
            string text = File.ReadAllText(file);
            (string head, string body) = SplitFrontmatter(text);
            string self = Path.GetFileNameWithoutExtension(rel);
            HashSet<string> linked = new(Brain.GetWikilinks(body).Select(l => l.Contains('/') ? l[(l.LastIndexOf('/') + 1)..] : l), StringComparer.OrdinalIgnoreCase);
            string newBody = body;
            foreach ((string needle, string title) in names)
            {
                if (title.Equals(self, StringComparison.OrdinalIgnoreCase) || linked.Contains(title))
                    continue;
                Match hit = FirstPlainMention(newBody, needle);
                if (!hit.Success)
                    continue;
                string replacement = needle == title ? $"[[{title}]]" : $"[[{title}|{hit.Value}]]";
                newBody = newBody[..hit.Index] + replacement + newBody[(hit.Index + hit.Length)..];
                linked.Add(title);
            }
            if (newBody == body)
                continue;
            Replace(file, head + newBody);
            changed++;
        }
        if (changed > 0)
            Brain.Index();
        return changed;

        static bool Usable(string name) => name.Length >= 3 && !commonTitles.Contains(name) && !Regex.IsMatch(name, @"^\d") && (name.Length >= 4 || name.All(c => !char.IsLetter(c) || char.IsUpper(c)));
    }

    private static Match FirstPlainMention(string body, string needle)
    {
        Regex word = new($@"(?<![\w\[|/.@#-]){Regex.Escape(needle)}(?![\w\]/@-])");
        foreach (Match match in word.Matches(body))
        {
            // Never inside a web address, a file path or inline code.
            int tokenStart = match.Index;
            while (tokenStart > 0 && !char.IsWhiteSpace(body[tokenStart - 1]))
                tokenStart--;
            string token = body[tokenStart..match.Index];
            if (token.Contains("://") || token.StartsWith("www.") || token.Contains('/') || body[..match.Index].Count(c => c == '`') % 2 == 1)
                continue;
            int lineStart = body.LastIndexOf('\n', Math.Max(0, match.Index - 1)) + 1;
            string line = body[lineStart..(body.IndexOf('\n', match.Index) is int e && e >= 0 ? e : body.Length)];
            if (line.TrimStart().StartsWith('#') || line.Contains("confidence:"))
                continue;
            int open = body.LastIndexOf("[[", match.Index, StringComparison.Ordinal), close = body.LastIndexOf("]]", match.Index, StringComparison.Ordinal);
            if (open > close)
                continue;
            return match;
        }
        return Match.Empty;
    }

    // Written by code, so a hub's member list is always exact.
    public static bool WriteHub(string name, string blurb, IEnumerable<string> members)
    {
        List<string> real = members.Select(m => Brain.GetNote(m)?.Title).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m).ToList();
        if (real.Count < 2)
            return false;
        string title = name.Contains('/') ? name[(name.LastIndexOf('/') + 1)..] : name;
        string body = $"# {title}\n\n{blurb.Trim()}\n\n## Members\n" + string.Join("\n", real.Select(m => $"- [[{m}]]")) + "\n";
        Note.Write(Brain.PathFor(name.Contains('/') ? name : $"Themes/{name}"), body, Brain.GetNote(name)?.Aliases ?? Array.Empty<string>(), null, type: NoteTypes.HUB);
        Brain.Index();
        return true;
    }

    public static List<string> Overgrown()
    {
        List<string> list = new();
        foreach (Note note in Database.AllNotes())
        {
            if (IsLog(note.Name) || string.Equals(note.Type, NoteTypes.HUB, StringComparison.OrdinalIgnoreCase))
                continue;
            int words = note.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (words > MAX_WORDS)
                list.Add(note.Name);
        }
        return list;
    }


    public static List<string> GroupsOf(string body)
    {
        Match match = groupsLine.Match(body);
        return match.Success ? Brain.GetWikilinks(match.Groups[1].Value).Select(g => g.Contains('/') ? g[(g.LastIndexOf('/') + 1)..] : g).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new();
    }

    public static string WithGroups(string body, IEnumerable<string> groups)
    {
        List<string> cleanGroups = groups.Where(g => g.Trim().Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string line = cleanGroups.Count == 0 ? "" : "**Groups:** " + string.Join(", ", cleanGroups.Select(g => $"[[{g}]]"));
        if (groupsLine.IsMatch(body))
            return cleanGroups.Count == 0 ? groupsLine.Replace(body, "").TrimStart('\n') : groupsLine.Replace(body, line, 1);
        return cleanGroups.Count == 0 ? body : line + "\n\n" + body.TrimStart();
    }

    public static List<string> KnownGroups() =>
        Database.AllNotes().Where(n => !IsLog(n.Name)).SelectMany(n => GroupsOf(n.Content)).Select(g => g.Contains('/') ? g[(g.LastIndexOf('/') + 1)..] : g)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static int SyncGroups()
    {
        Brain.Index();
        Dictionary<string, SortedSet<string>> members = new(StringComparer.OrdinalIgnoreCase);
        foreach (Note note in Database.AllNotes())
        {
            if (IsLog(note.Name))
                continue;
            foreach (string group in GroupsOf(note.Content))
            {
                if (group.Equals(note.Title, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!members.TryGetValue(group, out SortedSet<string>? set))
                    members[group] = set = new(StringComparer.OrdinalIgnoreCase);
                set.Add(note.Title);
            }
        }
        int written = 0;
        foreach ((string group, SortedSet<string> ms) in members)
        {
            // A real note of that name is the group; a Groups/ hub only when there is none.
            Note? note = Database.AllNotes().FirstOrDefault(n => n.Title.Equals(group, StringComparison.OrdinalIgnoreCase) && !n.Name.StartsWith("Groups/", StringComparison.OrdinalIgnoreCase))
                ?? Brain.GetNote(group);
            string line = "**Members:** " + string.Join(", ", ms.Select(m => $"[[{m}]]"));
            if (note is null)
            {
                Note.Write($"Groups/{Brain.PathFor(group)}", line, Array.Empty<string>(), null, type: NoteTypes.GROUP);
                written++;
                continue;
            }
            string body = note.Content.TrimEnd();
            string updated = membersLine.IsMatch(body + "\n") ? membersLine.Replace(body + "\n", line + "\n", 1).TrimEnd() : body + "\n\n" + line;
            if (updated == body)
                continue;
            Note.Write(note.Path, updated, note.Aliases, null);
            written++;
        }
        // A group nobody belongs to any more: its member list goes, and an empty hub goes with it.
        foreach (Note note in Database.AllNotes().ToList())
        {
            if (members.ContainsKey(note.Title) || !membersLine.IsMatch(note.Content + "\n"))
                continue;
            string rest = membersLine.Replace(note.Content + "\n", "").Trim();
            if (note.Name.StartsWith("Groups/", StringComparison.OrdinalIgnoreCase) && GroupsOf(rest).Count == 0 && Regex.Replace(rest, @"\*\*Groups:\*\*.*", "").Trim().Length == 0)
                note.Delete();
            else
                Note.Write(note.Path, rest, note.Aliases, null);
        }
        Brain.Index();
        return written;
    }

    private static void Replace(string file, string text)
    {
        string temp = file + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, file, overwrite: true);
    }
}
