using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.Listener;

// Short phrases in her current voice, made ahead of time so a slow reply never starts with silence.
internal static class Fillers
{
    private static readonly string[] first = ["Hmm.", "One sec.", "Let me think.", "Okay, hang on.", "Mm, let me see.", "Right, give me a second."];
    // Said only when the line plainly asks for that, so it never sounds like a stock phrase.
    private static readonly string[] remembering = ["Let me think back.", "Let me remember."];
    private static readonly string[] checking    = ["Let me check.", "Let me have a look."];
    private static readonly Regex asksToRemember = new(@"\b(remember|remind me|last time|did i (tell|say)|you know about|what do you know)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex asksToCheck    = new(@"\b(check|look (up|at|for)|search|find|weather|news|calendar|schedule|how much|what time)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] later = ["Still with you.", "Nearly there.", "Bear with me."];

    private static readonly object gate = new();
    private static readonly Dictionary<string, byte[]> clips = new();
    private static string voice = "";
    private static string last = "";
    private static bool preparing;

    /// <summary>Makes any missing clips one at a time, waiting while <paramref name="busy"/> says a reply needs the voice.</summary>
    internal static async Task Prepare(Func<bool> busy, ILogger? logger, CancellationToken ct)
    {
        lock (gate)
        {
            if (preparing)
                return;
            preparing = true;
        }
        try
        {
            foreach (string phrase in first.Concat(remembering).Concat(checking).Concat(later))
            {
                while (busy())
                    await Task.Delay(500, ct);
                if (Modules.Voice is not { } synth)
                    return;
                string current = VoiceKey(synth);
                lock (gate)
                {
                    if (voice != current)
                    {
                        clips.Clear();
                        voice = current;
                    }
                    if (clips.ContainsKey(phrase))
                        continue;
                }
                byte[] wav = await synth.Synthesise(phrase, ct);
                lock (gate)
                    if (wav.Length > 0 && voice == current)
                        clips[phrase] = wav;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger?.LogWarning("[Listener] couldn't prepare filler phrases: {Err}", ex.Message); }
        finally { lock (gate) preparing = false; }
    }

    /// <summary>A phrase other than the last one used, or null while none is ready in the current voice.</summary>
    internal static (string Text, byte[] Wav)? Pick(bool stillWaiting, string heard)
    {
        if (Modules.Voice is not { } synth)
            return null;
        lock (gate)
        {
            if (voice != VoiceKey(synth))
                return null;
            string[] fitting = stillWaiting ? later : asksToRemember.IsMatch(heard) ? remembering : asksToCheck.IsMatch(heard) ? checking : first;
            string[] ready = Ready(fitting);
            if (ready.Length == 0 && !stillWaiting)
                ready = Ready(first);
            if (ready.Length == 0)
                return null;
            last = ready[Random.Shared.Next(ready.Length)];
            return (last, clips[last]);
        }
    }

    private static string[] Ready(string[] phrases) => phrases.Where(p => clips.ContainsKey(p) && p != last).ToArray();

    private static string VoiceKey(IVoiceModule synth) => $"{synth.ActiveEngine}/{synth.ActiveModel}/{synth.GetVoiceSettings()}";
}
