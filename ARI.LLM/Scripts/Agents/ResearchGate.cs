namespace ARI.LLM;

internal static class ResearchGate
{
    // Real research takes many searches and pages, so these are generous.
    // Pause and self-assess.
    internal const int SEARCH_SOFT_LIMIT = 8;
    // Web search tools withdrawn for the rest of the turn.
    internal const int SEARCH_HARD_LIMIT = 20;
    // fetch_page withdrawn for the rest of the turn.
    internal const int READ_LIMIT        = 50;
}
