using System.Text.RegularExpressions;

namespace ARI.LLM;

// The "[Voice: …]" lines the Listener adds under a spoken message are notes for the reply, not things the speaker said.
internal static class VoiceNotes
{
    private static readonly Regex line = new(@"^\[Voice: .*$\n?", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex unsureNote = new(@"\n?\[Voice: the speech recogniser wasn't sure of: ([^\n]*?)\.[^\n]*\]", RegexOptions.Compiled);

    internal static string Strip(string text) => line.Replace(text, "").Trim();

    // For memory: a word the recogniser was unsure of becomes "[unclear]" in what was said, so a guess can't be kept as a fact.
    internal static string MaskUnsure(string text)
    {
        Match note = unsureNote.Match(text);
        if (!note.Success)
            return Strip(text);
        string spoken = Strip(unsureNote.Replace(text, ""));
        foreach (string word in note.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(CarriesMeaning))
            spoken = new Regex($"(?<![\\w']){Regex.Escape(word)}(?![\\w'])", RegexOptions.IgnoreCase).Replace(spoken, "[unclear]");
        return spoken;
    }

    // "the" or "an" misheard changes no fact, and blanking every one makes the rest hard to follow. "not" does.
    private static bool CarriesMeaning(string word) =>
        word.Length > 3 || word.Any(c => char.IsDigit(c) || char.IsUpper(c)) && word != "I" || word is "no" or "not";
}
