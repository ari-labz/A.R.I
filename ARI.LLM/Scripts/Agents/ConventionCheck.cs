using System.Text;
using System.Text.RegularExpressions;

namespace ARI.LLM;

// Flags the owner's mechanical C# conventions the moment a file is written, so she fixes them in a small edit instead of rewriting the file after review.
internal static class ConventionCheck
{
    private const int MAX_FINDINGS = 8;

    private sealed record Rule(Regex Pattern, string Message);

    private static readonly Rule[] csharpRules =
    [
        new(new Regex(@"(^|[\s(;])var\s+[A-Za-z@(]", RegexOptions.Compiled), "`var` — write the explicit type"),
        new(new Regex(@"(?<![\w.""])_[a-z]\w*", RegexOptions.Compiled), "leading underscore in a name — use camelCase"),
        new(new Regex(@"\b[a-z][a-z0-9]*_[a-z]\w*\b", RegexOptions.Compiled), "underscore in a name — use camelCase"),
        new(new Regex(@"\bstring\??\s+\w+\s*=\s*""""\s*[;,)]|=\s*string\.Empty\s*;", RegexOptions.Compiled), "string defaulted to empty — use null or a real value"),
    ];

    // Returns a note to append to the tool result, or null when the file is clean.
    internal static string? Review(string fullPath)
    {
        if (!fullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            return null;
        string[] lines = File.ReadAllLines(fullPath);
        List<string> findings = [];
        int total = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string code = CodeOnly(lines[i]);
            foreach (Rule rule in csharpRules)
            {
                if (!rule.Pattern.IsMatch(code))
                    continue;
                total++;
                if (findings.Count < MAX_FINDINGS)
                    findings.Add($"  line {i + 1}: {rule.Message}: {lines[i].Trim()}");
                break;
            }
        }
        if (total == 0)
            return null;
        StringBuilder note = new();
        note.Append($"\n[Conventions: {total} line(s) in this file break the coding conventions. Fix them now with small edits, not a rewrite:\n");
        note.Append(string.Join("\n", findings));
        if (total > findings.Count)
            note.Append($"\n  …and {total - findings.Count} more of the same kind.");
        note.Append(']');
        return note.ToString();
    }

    // Strips string literals and line comments so names inside them don't count; an empty literal stays empty.
    private static string CodeOnly(string line)
    {
        string noStrings = Regex.Replace(line, @"@?\$?""(?:[^""\\]|\\.)+""", "\"x\"");
        int comment = noStrings.IndexOf("//", StringComparison.Ordinal);
        return comment >= 0 ? noStrings[..comment] : noStrings;
    }
}
