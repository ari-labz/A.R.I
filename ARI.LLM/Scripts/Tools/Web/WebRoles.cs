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

    internal static IEnumerable<string> SearchTools() => PluginTools.Names.Where(IsSearch);
}
