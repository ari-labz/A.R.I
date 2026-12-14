using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.Common;

namespace ARI.LLM;

/// <summary>Only on a call, where she answers without thinking so there is no silence. For the few things that deserve it she says so first, and the
/// thinking is written as this call's own argument: turning the model's thinking on would change the prompt and read the whole conversation again.</summary>
internal sealed class ThinkAloud(Thread thread) : Tool
{
    private static readonly Regex say = new(@"""to_them""\s*:\s*(?<text>""(?:[^""\\]|\\.)*"")", RegexOptions.Compiled);
    private static readonly Regex aboutThem = new(@"\b(he|she|they|him|them|his|her|their|the user|user)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int MAX_SPOKEN_WORDS = 12;
    // She reached for it on "can you hear me?", and hearing "let me think" every time is worse than any wait. So the message has to look hard:
    // a decision, a sum, a plan, a cause, a comparison, or simply long.
    private static readonly Regex hard = new(@"\b(should i|shall i|should \w+ .*\bor|which (one|of|is|would)|better|worth it|decide|decision|choose|compare|versus|vs|pros and cons|work out|figure out|calculate|add up|plan|strategy|why (is|does|did|do|are|isn't|won't|can't)|how (much|many|long|far|would|should|do|can) |what time (do|would|will|should)|what went wrong|explain|advice|what would happen)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int LONG_MESSAGE_WORDS = 30;
    private const string JUST_ANSWER = "No need to think about this one. Answer them now, in a sentence or two.";
    private bool said;

    internal static bool LooksHard(string message) =>
        hard.IsMatch(message) || message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= LONG_MESSAGE_WORDS;

    // Null when it may go ahead.
    private string? Refusal()
    {
        // She had already answered, and given another turn at it she answered again.
        if (thread.streamingResponse?.StreamText is { } soFar && Regex.Replace(soFar, "<!--.*?-->", "").Trim().Length > 0)
            return NOT_NEEDED;
        string message = VoiceNotes.Strip(thread.History.OfType<Prompt>().LastOrDefault()?.Text ?? "");
        return LooksHard(message) ? null : JUST_ANSWER;
    }

    internal override string Name => "think";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "think",
            description = "Stop and think before you answer, out of their hearing. Use it when answering straight off would be a guess: weighing a decision, a plan, " +
                          "a sum with several steps, working out what went wrong, a question with several parts. Never for greetings, chat, jokes, simple facts, opinions or how you feel. " +
                          "If you could answer in one breath, answer. Write nothing before calling it: what they hear is in to_them.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    to_them  = new { type = "string", description = "Spoken to them this instant, in your own voice, so they know you're thinking. Three to eight words said TO them, like 'ooh, let me think about that' or 'hang on, working it out', in your own words and different every time. Never your reasoning, never about them." },
                    thoughts = new { type = "string", description = "Your working, for you alone. Go through it step by step in short notes, check it, and end with what you'll tell them. Under 120 words." },
                },
                required   = new[] { "to_them", "thoughts" }
            }
        }
    };

    // Spoken as soon as it is written, not once the thinking is done.
    internal override string? StreamingPreCheck(Thread _, string partialArgs)
    {
        if (said)
            return null;
        // Stopped before the thinking is written, so being wrong costs her half a second.
        if (Refusal() is { } no)
            return no;
        if (say.Match(partialArgs) is { Success: true } m)
            Speak(JsonSerializer.Deserialize<string>(m.Groups["text"].Value));
        return null;
    }

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (!said && Refusal() is { } no)
            return Task.FromResult<ToolResult>(no);
        if (!said)
            Speak(ToolArgs.Str(ToolArgs.Parse(argsJson), "to_them"));
        said = false;
        return Task.FromResult<ToolResult>("Now tell them, in plain speech. They have only heard what you said first, so don't repeat it.");
    }

    private void Speak(string? text)
    {
        said = true;
        text = (text ?? "").Trim();
        // She sometimes starts her reasoning here, which was then read out: "He's asking about...".
        if (text.Length == 0 || text.Split(' ').Length > MAX_SPOKEN_WORDS || aboutThem.IsMatch(text))
            text = "Let me think about that.";
        (Modules.Llm as LLMModule)?.SayOnCall(thread.Key, text);
    }
}
