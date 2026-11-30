namespace ARI.BrainVault;

// Keeps the graph's shape correct, which is a separate job from reading and writing a note: Refactor calls these to fix
// defects that slip past Engram's placement.
public static class GraphMaintenance
{
    // Engram places a folder's notes correctly but doesn't always create the hub note beside it (Pets/ → Pets.md).
    public static int EnsureHubNotes()
    {
        int created = 0;
        foreach (string dir in Directory.EnumerateDirectories(Brain.VaultRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(Brain.VaultRoot, dir).Replace(Path.DirectorySeparatorChar, '/');
            bool hidden = relative.Split('/').Any(segment => segment.StartsWith('.'));
            bool hasNotes = Directory.EnumerateFiles(dir, "*.md").Any();
            bool hasHub = File.Exists($"{dir}.md");
            if (hidden || !hasNotes || hasHub)
                continue;

            string name = Path.GetFileName(dir);
            Note.Write($"{relative}.md", $"# {name}\n\nHub for {name}.\n", Array.Empty<string>(), null, type: NoteTypes.HUB);
            created++;
        }
        if (created > 0)
            Brain.Index();
        return created;
    }

    // The write phase sometimes appends a descriptor to a known title ("Person A — User"), which would leave a duplicate;
    // the variant becomes an alias on the base note.
    public static int MergeTitleVariants()
    {
        int merged = 0;
        List<string> titles = Brain.GetTitles();
        HashSet<string> titleSet = new(titles, StringComparer.OrdinalIgnoreCase);
        foreach (string title in titles)
        {
            int cut = title.IndexOf(" — ", StringComparison.Ordinal);
            if (cut < 0)
                cut = title.IndexOf(" - ", StringComparison.Ordinal);
            if (cut <= 0)
                continue;

            string baseTitle = title[..cut].Trim();
            bool isVariant = baseTitle.Length > 0 && !baseTitle.Equals(title, StringComparison.OrdinalIgnoreCase) && titleSet.Contains(baseTitle);
            if (isVariant && Brain.MergeNotes(title, baseTitle))
                merged++;
        }
        return merged;
    }

    public static int EnsureHubChildLinks()
    {
        int updated = 0;
        foreach (Note hub in Database.AllNotes())
        {
            if (!hub.HasChildren())
                continue;

            string content = hub.Content;
            List<string> linked = Brain.GetWikilinks(content);
            List<Note> missing = hub.GetChildren()
                .Where(child => !linked.Contains(child.Title, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (missing.Count == 0)
                continue;

            string additions = string.Join('\n', missing.Select(child => $"- [[{child.Title}]]"));
            content = content.Contains("## Members")
                ? content.Replace("## Members", $"## Members\n{additions}")
                : $"{content.TrimEnd()}\n\n## Members\n{additions}\n";
            Note.Write(hub.Path, content, hub.Aliases, null);
            updated++;
        }
        if (updated > 0)
            Brain.Index();
        return updated;
    }

    public static int CleanUnknownStubs()
    {
        int cleaned = 0;
        foreach (Note stub in Database.UnknownStubs())
        {
            Note? owner = Database.AliasOwner(stub.Title, stub.id);
            if (owner is null)
                continue;

            stub.MergeInto(owner);
            cleaned++;
        }
        return cleaned;
    }
}
