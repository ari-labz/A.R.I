namespace ARI.LLM;

// Reading and searching are budgeted apart.
internal static class WebRoles
{
    internal const string SEARCH_CARD = "web_search";

    internal const string NO_RELEVANT_PREFIX = "No relevant results for";

    internal const string READ_TOOL = "fetch_page";

    internal static bool IsSearch(string name) => PluginTools.Find(name)?.Tool.Card == SEARCH_CARD;
    internal static bool IsRead(string name) => name == READ_TOOL;
    internal static bool IsWeb(string name) => IsRead(name) || IsSearch(name);

    // The browser does many jobs; only its search action is a search.
    internal static bool IsBrowserSearch(string name, string argsJson)
        => name == "browser" && string.Equals(ToolCallParser.TryExtractJsonString(argsJson, "action"), "search", StringComparison.OrdinalIgnoreCase);

    // Said beside an empty search, which is when she needs to know there is another way to look.
    internal const string BROWSER_HINT = "\n\n[You can also look with your own browser: tool \"browser\", action \"search\" (text = what to look for; add url, such as wikipedia.org, to search inside one site). " +
                                         "If you don't have it loaded, ask tool_search for \"browser\".]";

    internal static IEnumerable<string> SearchTools() => PluginTools.Names.Where(IsSearch);
}
