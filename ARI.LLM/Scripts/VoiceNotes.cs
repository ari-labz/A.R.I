using System.Text.RegularExpressions;

namespace ARI.LLM;

// The "[Voice: …]" lines the Listener adds under a spoken message are notes for the reply, not things the speaker said.
internal static class VoiceNotes
{
    private static readonly Regex line = new(@"^\[Voice: .*$\n?", RegexOptions.Multiline | RegexOptions.Compiled);

    internal static string Strip(string text) => line.Replace(text, "").Trim();
}
