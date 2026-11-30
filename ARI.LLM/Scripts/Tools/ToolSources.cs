using System.Text.RegularExpressions;

namespace ARI.LLM;

internal static class ToolSources
{
    private static Dictionary<string, (string File, string Code)>? index;
    private static readonly object gate = new();

    private static readonly Regex declaredName = new(@"\bName\s*=>\s*""([a-z][a-z0-9_]*)""|\bname\s*=\s*""([a-z][a-z0-9_]*)""|^\s*\[Tool\(\s*""([a-z][a-z0-9_]*)""", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex factoryKey   = new(@"\[""([a-z][a-z0-9_]*)""\]\s*=", RegexOptions.Compiled);

    internal static (string File, string Code)? For(string toolName)
    {
        lock (gate) index ??= Build();
        return index.TryGetValue(toolName, out (string File, string Code) hit) ? hit : null;
    }

    private static readonly Regex Literal = new(@"description\s*=\s*((?:\$?@?""(?:\\.|""""|[^""\\])*""\s*\+?\s*)+)", RegexOptions.Compiled);
    private static readonly Regex piece = new(@"""((?:\\.|[^""\\])*)""", RegexOptions.Compiled);

    internal static string DescriptionOf(string toolName)
    {
        if (For(toolName) is not { } src)
            return "";
        Match decl = Regex.Match(src.Code, $@"\bname\s*=\s*""{Regex.Escape(toolName)}""");
        if (!decl.Success)
            return "";
        Match m = Literal.Match(src.Code, decl.Index);
        if (!m.Success)
            return "";
        string text = string.Concat(piece.Matches(m.Groups[1].Value).Select(p => Regex.Unescape(p.Groups[1].Value)));
        return text.Length > 300 ? text[..300].TrimEnd() + "…" : text;
    }

    private static Dictionary<string, (string File, string Code)> Build()
    {
        Dictionary<string, (string File, string Code)> map = new(StringComparer.OrdinalIgnoreCase);
        System.Reflection.Assembly asm = typeof(ToolSources).Assembly;
        List<(string File, string Code)> files = new();
        foreach (string res in asm.GetManifestResourceNames().Where(n => n.StartsWith("ToolSource/", StringComparison.Ordinal)))
        {
            using Stream? s = asm.GetManifestResourceStream(res);
            if (s is null)
                continue;
            using StreamReader r = new(s);
            files.Add((res["ToolSource/".Length..].Replace('\\', '/'), r.ReadToEnd()));
        }

        // ToolFactories.cs only for tools defined inline there.
        foreach ((string file, string code) in files.Where(f => !f.File.EndsWith("ToolFactories.cs") && !f.File.StartsWith("Custom/")))
            foreach (Match m in declaredName.Matches(code))
            {
                string name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                map.TryAdd(name, (file, code));
            }
        foreach ((string file, string code) in files.Where(f => f.File.EndsWith("ToolFactories.cs")))
            foreach (Match m in factoryKey.Matches(code))
                map.TryAdd(m.Groups[1].Value, (file, code));
        return map;
    }
}
