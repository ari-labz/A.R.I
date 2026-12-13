using System.Text.RegularExpressions;

namespace ARI.LLM;

/// <summary>How Ari reaches her owner about something: in the app, by ringing, or on Discord. Carried in a reminder's or wake's private context, which is stored as plain text.</summary>
internal static class ReachBy
{
    internal const string MESSAGE = "message", CALL = "call", DISCORD = "discord";
    internal static readonly string[] Options = [MESSAGE, CALL, DISCORD];

    private static readonly Regex tag = new(@"\n?\[reach by: (?<how>\w+)\]", RegexOptions.Compiled);

    internal static string Describe(string aboutCalls) =>
        "How to reach them. 'message' (the usual one) writes in the app and notifies their phone; 'discord' messages them there, when that's where they've been talking to you or they asked for it; " + aboutCalls;

    internal static string Tag(string? context, string how) =>
        how is CALL or DISCORD ? (context ?? "").TrimEnd() + $"\n[reach by: {how}]" : context ?? "";

    internal static (string Context, string How) Untag(string? context)
    {
        Match m = tag.Match(context ?? "");
        return m.Success ? (tag.Replace(context!, "").Trim(), m.Groups["how"].Value) : (context ?? "", MESSAGE);
    }
}
