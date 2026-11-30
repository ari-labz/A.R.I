namespace ARI.API;

// Deterministic, so she never has to notice we're coding now herself.
public static class ProjectCodeRules
{
    // Category is descriptive free text, but a project the user describes as a note collection is not code.
    private static readonly string[] noteCategoryWords = ["vault", "notes", "obsidian", "journal", "wiki"];

    public static bool RunsAsCode(Project project)
    {
        if (project.RootPath is { } root && Directory.Exists(root))
            return !Directory.Exists(Path.Combine(root, ".obsidian"));

        // Nothing on the server to inspect, and the desktop app is a coding client, so code unless described as notes.
        return !noteCategoryWords.Any(w => project.Category.Contains(w, StringComparison.OrdinalIgnoreCase));
    }
}
