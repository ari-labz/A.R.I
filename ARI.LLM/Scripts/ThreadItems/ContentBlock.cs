using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ARI.LLM;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextBlock), "text")]
[JsonDerivedType(typeof(Thinking),  "thinking")]
[JsonDerivedType(typeof(Reading),    "reading")]
[JsonDerivedType(typeof(Previewing), "previewing")]
[JsonDerivedType(typeof(Reverting),  "reverting")]
[JsonDerivedType(typeof(Deleting),  "deleting")]
[JsonDerivedType(typeof(Moving),    "moving")]
[JsonDerivedType(typeof(Listing),   "listing")]
[JsonDerivedType(typeof(Searching), "searching")]
[JsonDerivedType(typeof(WebSearching), "webSearching")]
[JsonDerivedType(typeof(Browsing),     "browsing")]
[JsonDerivedType(typeof(Finding),   "finding")]
[JsonDerivedType(typeof(Running),    "running")]
[JsonDerivedType(typeof(RunningGit), "git")]
[JsonDerivedType(typeof(Delegating), "delegating")]
[JsonDerivedType(typeof(StartingAgent), "startingAgent")]
[JsonDerivedType(typeof(WaitingOnAgent), "waitingOnAgent")]
[JsonDerivedType(typeof(MessagingUser),  "messagingUser")]
[JsonDerivedType(typeof(ClosingDm),      "closingDm")]
[JsonDerivedType(typeof(Building),   "building")]
[JsonDerivedType(typeof(Editing),   "editing")]
[JsonDerivedType(typeof(Writing),   "writing")]
[JsonDerivedType(typeof(Subthread), "subthread")]
[JsonDerivedType(typeof(PlanProposed), "plan")]
[JsonDerivedType(typeof(PersonaEdit),  "personaEdit")]
[JsonDerivedType(typeof(ModeSwitch),   "mode")]
public abstract class ContentBlock
{
    /// ##########################
    ///     Constants
    /// ##########################
    protected const int MAX_TITLE_DISPLAY_LENGTH = 90;

    public State State { get; set; } = State.Streaming;

    public bool IsVisible { get; set; } = true;

    // Included in the model's context on later turns but hidden from the user.
    [JsonIgnore]
    public string? AdditionalContext { get; set; }

    public abstract override string ToString();
    /// ##########################


    /// ##########################
    ///     Legacy marker parsing (removed in the streaming-into-blocks rework).
    /// ##########################
    private static readonly Regex markerRe = new(
        @"(?<div><div class=""tool-use"">(?<dinner>.*?)</div>)" +
        @"|(?<start><!--ari-tool-start:(?<sname>[^:]+):(?<slabel>[^>]*?)-->)" +
        @"|(?<done><!--ari-tool-done:(?<dname>[^:]+):(?<dlabel>[^>]*?)-->)" +
        @"|(?<end><!--ari-tool-end:(?<ename>[^:]+):(?<elabel>[^>]*?)-->)" +
        @"|(?<err><!--ari-tool-error:(?<rname>[^:]+):(?<rlabel>[^>]*?)-->)" +
        @"|(?<sub><!--ari-subthread:(?<subkey>[^|>]+)\|(?<sublabel>[^>]*?)-->)" +
        @"|(?<plan><!--ari-plan-proposed-->)" +
        @"|(?<persona><!--ari-persona-edit:(?<pid>[^>]*?)-->)" +
        @"|(?<mode><!--ari-tool-mode:(?<mname>[^:]+):(?<mlabel>[^>]*?)-->)" +
        @"|(?<batch><!--ari-batch-end-->)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    // What a plain-text channel shows.
    public static string PlainText(string content)
    {
        System.Text.StringBuilder sb = new();
        foreach (ContentBlock block in Parse(content))
            if (block is TextBlock tb)
                sb.Append(tb.Text);
        return Regex.Replace(sb.ToString(), @"<!--ari-[^>]*?-->", "", RegexOptions.Singleline).Trim();
    }

    public static List<ContentBlock> Parse(string content)
    {
        List<ContentBlock> blocks = new();
        int pos = 0;

        // Keyed by name:file until their end or batch marker.
        Dictionary<string, DiffCard> pendingDiff = new();

        void FlushText(int upto)
        {
            if (upto > pos)
            {
                string text = content[pos..upto];
                if (text.Length > 0)
                    blocks.Add(new TextBlock { Text = text });
            }
        }

        foreach (Match m in markerRe.Matches(content))
        {
            // Finalises the already-pushed start card in place, so no new block.
            if (m.Groups["end"].Success)
            {
                FlushText(m.Index);
                string name = m.Groups["ename"].Value;
                if (FromTool(name) is DiffCard && pendingDiff.TryGetValue($"{name}:{DiffFile(m.Groups["elabel"].Value)}", out DiffCard? open))
                    // The richer end label carries counts and the patch.
                    open.Fill(m.Groups["elabel"].Value);
                pos = m.Index + m.Length;
                continue;
            }
            // Absorbed: it produces no block.
            if (m.Groups["batch"].Success)
            {
                FlushText(m.Index);
                foreach (DiffCard c in pendingDiff.Values)
                    c.Flip();
                pendingDiff.Clear();
                pos = m.Index + m.Length;
                continue;
            }

            // The owning Response splices the child's blocks in.
            if (m.Groups["sub"].Success)
            {
                FlushText(m.Index);
                blocks.Add(new Subthread { ChildKey = m.Groups["subkey"].Value, Label = m.Groups["sublabel"].Value });
                pos = m.Index + m.Length;
                continue;
            }

            FlushText(m.Index);
            Card? card = ToCard(m);
            if (card is not null)
            {
                blocks.Add(card);
                // So its end or batch marker finalises this same card.
                if (card is DiffCard d && m.Groups["start"].Success)
                    pendingDiff[$"{m.Groups["sname"].Value}:{DiffFile(m.Groups["slabel"].Value)}"] = d;
            }
            else
            {
                blocks.Add(new TextBlock { Text = m.Value });
            }
            pos = m.Index + m.Length;
        }

        FlushText(content.Length);
        return blocks;
    }

    private static string DiffFile(string label)
    {
        int bar = label.IndexOf('|');
        return bar < 0 ? label : label[..bar];
    }

    private static Card? ToCard(Match m)
    {
        if (m.Groups["div"].Success)
        {
            string inner = m.Groups["dinner"].Value;
            int    space = inner.IndexOf(' ');
            // Delegating: becomes Delegating.
            string verb  = (space < 0 ? inner : inner[..space]).TrimEnd(':');
            string label = space < 0 ? ""    : inner[(space + 1)..];
            return Build(FromVerb(verb), State.Streaming, m.Value, label);
        }
        if (m.Groups["start"].Success)
            return Build(FromTool(m.Groups["sname"].Value), State.Streaming, m.Value, m.Groups["slabel"].Value);
        if (m.Groups["done"].Success)
            return Build(FromTool(m.Groups["dname"].Value), State.Complete, m.Value, m.Groups["dlabel"].Value);
        if (m.Groups["end"].Success)
            return Build(FromTool(m.Groups["ename"].Value), State.Complete, m.Value, m.Groups["elabel"].Value);
        if (m.Groups["err"].Success)
            return Build(FromTool(m.Groups["rname"].Value), State.Error, m.Value, m.Groups["rlabel"].Value);
        if (m.Groups["plan"].Success)
            return Build(new PlanProposed(), State.Complete, m.Value, "");
        if (m.Groups["persona"].Success)
            return Build(new PersonaEdit(), State.Complete, m.Value, m.Groups["pid"].Value);
        if (m.Groups["mode"].Success)
            return Build(new ModeSwitch(), State.Complete, m.Value, m.Groups["mlabel"].Value);
        return null;
    }

    private static Card? Build(Card? card, State state, string marker, string label)
    {
        if (card is null)
            return null;
        card.State  = state;
        card.Marker = marker;
        card.Fill(label);
        return card;
    }

    private static Card? FromTool(string name) => name switch
    {
        "read_file"      => new Reading(),
        "preview_file"   => new Previewing(),
        "list_directory" => new Listing(),
        "search_files"   => new Searching(),
        "fetch_page"     => new Browsing(),
        "edit_file"      => new Editing(),
        "edit_files"     => new Editing(),
        "write_file"     => new Writing(),
        "run_command"    => new Running(),
        "git"            => new RunningGit(),
        "find_files"     => new Finding(),
        "delete_file"    => new Deleting(),
        "move_file"      => new Moving(),
        "revert_file"    => new Reverting(),
        "spawn_coder"    => new Delegating(),
        "build_project"  => new Building(),
        "spawn_agent"    => new StartingAgent(),
        "wait_for_agent" => new WaitingOnAgent(),
        _                => FromPlugin(name)
    };

    private static Card? FromPlugin(string name) => PluginTools.Find(name)?.Tool.Card switch
    {
        "messaging"          => new MessagingUser { Tool = name },
        "closing"            => new ClosingDm { Tool = name },
        WebRoles.SEARCH_CARD  => new WebSearching { Tool = name },
        // Saved threads still show search_web's card from before web search became a plugin.
        _                    => name == "search_web" ? new WebSearching { Tool = name } : null
    };

    private static Card? FromVerb(string verb) => verb switch
    {
        "Reading"    => new Reading(),
        "Previewing" => new Previewing(),
        "Listing"    => new Listing(),
        "Searching"  => new Searching(),
        "Searching the web" => new WebSearching(),
        "Browsing"   => new Browsing(),
        "Editing"    => new Editing(),
        "Writing"    => new Writing(),
        "Running"    => new Running(),
        "Running git" => new RunningGit(),
        "Finding"    => new Finding(),
        "Deleting"   => new Deleting(),
        "Moving"     => new Moving(),
        "Reverting"  => new Reverting(),
        "Delegating" => new Delegating(),
        "Building"   => new Building(),
        "Spawning Agent:"   => new StartingAgent(),
        "Waiting For:"      => new WaitingOnAgent(),
        _            => null
    };
    /// ##########################
}

public sealed class TextBlock : ContentBlock
{
    public string Text { get; set; } = "";
    public override string ToString() => Text;
}

public sealed class Thinking : ContentBlock
{
    public string Text { get; set; } = "";
    public override string ToString() => Text;
}

public abstract class Card : ContentBlock
{
    // Round-trip fidelity.
    [JsonIgnore]
    public string Marker { get; set; } = "";

    [JsonIgnore]
    protected abstract string ToolName { get; }

    [JsonIgnore]
    protected abstract (string Present, string Past) Verbs { get; }

    [JsonIgnore]
    protected virtual string Label => "";

    public virtual string Render() =>
        $"<!--ari-tool-{(State == State.Complete ? "done" : "start")}:{ToolName}:{MarkerEsc(Label)}-->";

    public override string ToString() => Marker.Length > 0 ? Marker : Render();

    public virtual void Flip() { if (State != State.Error) State = State.Complete; }

    // For cards whose done form reports something only the result knows.
    public virtual void Flip(string result) => Flip();

    protected static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // -- would close the HTML comment.
    protected static string MarkerEsc(string s) => s.Replace("--", "&#45;&#45;").Replace(">", "&gt;");

    protected internal abstract void Fill(string label);
}

public abstract class FileCard : Card
{
    public string FileName { get; set; } = "";
    protected override string Label => FileName;
    protected internal override void Fill(string label) => FileName = label;
}

public sealed class Reading : FileCard
{
    protected override string ToolName => "read_file";
    protected override (string, string) Verbs => ("Reading", "Read");
}

public sealed class Previewing : FileCard
{
    protected override string ToolName => "preview_file";
    protected override (string, string) Verbs => ("Previewing", "Previewed");
}

public sealed class Deleting : FileCard
{
    protected override string ToolName => "delete_file";
    protected override (string, string) Verbs => ("Deleting", "Deleted");
}

public sealed class Moving : FileCard
{
    protected override string ToolName => "move_file";
    protected override (string, string) Verbs => ("Moving", "Moved");
}

public sealed class Reverting : FileCard
{
    protected override string ToolName => "revert_file";
    protected override (string, string) Verbs => ("Reverting", "Reverted");
}

public sealed class Listing : Card
{
    public string Path { get; set; } = "";
    protected override string Label => Path;
    protected override string ToolName => "list_directory";
    protected override (string, string) Verbs => ("Listing", "Listed");
    protected internal override void Fill(string label) => Path = label;
}

public sealed class Searching : Card
{
    public string Pattern { get; set; } = "";
    protected override string Label => Pattern;
    protected override string ToolName => "search_files";
    protected override (string, string) Verbs => ("Searching", "Searched");
    protected internal override void Fill(string label) => Pattern = label;
}

public sealed class Finding : Card
{
    public string Pattern { get; set; } = "";
    protected override string Label => Pattern;
    protected override string ToolName => "find_files";
    protected override (string, string) Verbs => ("Finding", "Found");
    protected internal override void Fill(string label) => Pattern = label;
}

// The query is shown as typed so a bad query is visible in the thread.
public sealed class WebSearching : Card
{
    public string Query           { get; set; } = "";
    // -1 is not known yet, while streaming.
    public int    Results         { get; set; } = -1;
    public int EnginesDown { get; set; }
    public bool NothingRelevant { get; set; }
    public string Tool            { get; set; } = "search_web";

    protected override string ToolName => Tool;

    internal static string Starting(string tool, string argsJson)
    {
        string query = "";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
            if (doc.RootElement.TryGetProperty("query", out JsonElement q))
                query = q.GetString() ?? "";
        }
        catch { }
        return new WebSearching { Tool = tool, Query = query }.Render();
    }
    protected override (string, string) Verbs => ("Searching the web", "Searched");
    protected override string Label => Query;

    protected internal override void Fill(string label)
    {
        string[] parts = label.Split('|');
        Query = parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string p = parts[i];
            if      (p.StartsWith("n=",    StringComparison.Ordinal) && int.TryParse(p[2..], out int n))
                Results = n;
            else if (p.StartsWith("down=", StringComparison.Ordinal) && int.TryParse(p[5..], out int d))
                EnginesDown = d;
            else if (p == "none")
                NothingRelevant = true;
        }
    }

    public override void Flip(string result)
    {
        NothingRelevant = result.StartsWith(WebRoles.NO_RELEVANT_PREFIX, StringComparison.Ordinal);

        // Counting markers is cheaper than re-parsing the payload.
        int count = 0;
        foreach (string line in result.Split('\n'))
            if (line.StartsWith('[') && line.Length > 2 && char.IsDigit(line[1]))
                count++;
        Results = NothingRelevant ? 0 : count;

        Match down = Regex.Match(result, @"\[Search degraded: (\d+) of");
        if (down.Success)
            EnginesDown = int.Parse(down.Groups[1].Value);

        Flip();
    }

    public override string Render()
    {
        if (State != State.Complete)
            return $"<!--ari-tool-start:{ToolName}:{MarkerEsc(Query)}-->";
        string extra = NothingRelevant ? "|none" : $"|n={Results}";
        if (EnginesDown > 0)
            extra += $"|down={EnginesDown}";
        return $"<!--ari-tool-done:{ToolName}:{MarkerEsc(Query)}{extra}-->";
    }
}

// Flips to the page's real title once read.
public sealed class Browsing : Card
{
    public string Url   { get; set; } = "";
    public string Title { get; set; } = "";

    protected override string ToolName => "fetch_page";
    protected override (string, string) Verbs => ("Browsing", "Read");
    protected override string Label => Url;

    protected internal override void Fill(string label)
    {
        string[] parts = label.Split('|');
        Url = parts[0];
        for (int i = 1; i < parts.Length; i++)
            if (parts[i].StartsWith("t=", StringComparison.Ordinal))
                Title = parts[i][2..];
    }

    public override void Flip(string result)
    {
        // Jina Reader leads with Title:, the Reddit summariser with **title**.
        foreach (string raw in result.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (line.StartsWith("Title:", StringComparison.OrdinalIgnoreCase))
                Title = line[6..].Trim();
            else if (line.StartsWith("**", StringComparison.Ordinal) && line.EndsWith("**", StringComparison.Ordinal) && line.Length > 4)
                Title = line[2..^2].Trim();
            break;
        }
        if (Title.Length > MAX_TITLE_DISPLAY_LENGTH)
            Title = Title[..MAX_TITLE_DISPLAY_LENGTH].TrimEnd() + "…";
        Title = Title.Replace('|', '-');
        Flip();
    }

    public override string Render()
    {
        if (State != State.Complete)
            return $"<!--ari-tool-start:{ToolName}:{MarkerEsc(Url)}-->";
        string extra = Title.Length > 0 ? $"|t={MarkerEsc(Title)}" : "";
        return $"<!--ari-tool-done:{ToolName}:{MarkerEsc(Url)}{extra}-->";
    }
}

public sealed class Running : Card
{
    public string Command { get; set; } = "";
    protected override string Label => Command;
    protected override string ToolName => "run_command";
    protected override (string, string) Verbs => ("Running", "Ran");
    protected internal override void Fill(string label) => Command = label;
}

public sealed class RunningGit : Card
{
    private const int MAX_FAILURE_CHARS = 120;
    private string failure = "";

    public string Command { get; set; } = "";
    protected override string Label => Command;
    protected override string ToolName => "git";
    protected override (string, string) Verbs => ("Running git", "Ran git");
    protected internal override void Fill(string label) => Command = label;

    public override void Flip(string result)
    {
        if (!Regex.IsMatch(result, @"^git \w+ exited \d+"))
        {
            Flip();
            return;
        }
        State = State.Error;
        string firstLine = result.Split('\n').Skip(1).FirstOrDefault(line => line.Trim().Length > 0) ?? "";
        failure = firstLine.Trim().Length > MAX_FAILURE_CHARS ? $"{firstLine.Trim()[..MAX_FAILURE_CHARS]}…" : firstLine.Trim();
    }

    public override string Render() =>
        State == State.Error
            ? $"<!--ari-tool-error:git:{MarkerEsc(Command)}:{MarkerEsc(failure)}-->"
            : base.Render();
}

public sealed class Delegating : Card
{
    public string Task { get; set; } = "";
    protected override string Label => Task;
    protected override string ToolName => "spawn_coder";
    protected override (string, string) Verbs => ("Delegating", "Delegated");
    protected internal override void Fill(string label) => Task = label;
}

public sealed class StartingAgent : Card
{
    // Named Task so the UI reads it like Delegating's.
    public string Task { get; set; } = "";
    protected override string Label => Task;
    protected override string ToolName => "spawn_agent";
    protected override (string, string) Verbs => ("Spawning Agent:", "Spawned Agent:");
    protected internal override void Fill(string label) => Task = label;
}

public sealed class WaitingOnAgent : Card
{
    private const int MAX_REPORT_CHARS = 20_000;

    // Named Task so the UI reads it like Delegating's.
    public string  Task    { get; set; } = "";
    public int Count { get; set; } = 1;
    public bool Partial { get; set; }
    public string? Report  { get; set; }         // base64 UTF-8, like a diff card's patch

    protected override string Label => Task;
    protected override string ToolName => "wait_for_agent";
    protected override (string, string) Verbs => ("Waiting For:", "complete");

    protected internal override void Fill(string label)
    {
        string[] parts = label.Split('|');
        Task = parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string p = parts[i];
            if      (p.StartsWith("n=", StringComparison.Ordinal) && int.TryParse(p[2..], out int n))
                Count = n;
            else if (p == "p")
                Partial = true;
            else if (p.StartsWith("r=", StringComparison.Ordinal))
                Report = p[2..];
        }
    }

    public override void Flip(string result)
    {
        string report = result.Trim();
        Partial = report.Contains(" is still running.", StringComparison.Ordinal);
        if (report.Length > MAX_REPORT_CHARS)
            report = report[..MAX_REPORT_CHARS] + "\n…";
        Report = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(report));
        Flip();
    }

    public override string Render()
    {
        string head = $"{MarkerEsc(Task)}|n={Count}";
        if (State != State.Complete)
            return $"<!--ari-tool-start:{ToolName}:{head}-->";
        string extra = (Partial ? "|p" : "") + (Report is { Length: > 0 } ? $"|r={Report}" : "");
        return $"<!--ari-tool-done:{ToolName}:{head}{extra}-->";
    }
}

public sealed class MessagingUser : Card
{
    public string Tool    { get; set; } = "";
    public string Name    { get; set; } = "";
    public bool Wait { get; set; }
    public bool Replied { get; set; }

    protected override string Label => Name;
    protected override string ToolName => Tool;
    protected override (string, string) Verbs => ("Messaging", "Messaged");

    protected internal override void Fill(string label)
    {
        string[] parts = label.Split('|');
        Name = parts[0];
        Wait    = parts.Contains("wait");
        Replied = parts.Contains("replied");
    }

    public override void Flip(string result)
    {
        Replied = Wait && result.Contains("\n" + Conversations.REPORT_PREFIX, StringComparison.Ordinal);
        Flip();
    }

    public override string Render()
    {
        string flags = (Wait ? "|wait" : "") + (State == State.Complete && Replied ? "|replied" : "");
        return $"<!--ari-tool-{(State == State.Complete ? "done" : "start")}:{ToolName}:{MarkerEsc(Name)}{flags}-->";
    }
}

public sealed class ClosingDm : Card
{
    public string Tool { get; set; } = "";
    public string Name { get; set; } = "";
    protected override string Label => Name;
    protected override string ToolName => Tool;
    protected override (string, string) Verbs => ("Closing DM with", "Closed DM with");
    protected internal override void Fill(string label) => Name = label;
}

public sealed class Building : Card
{
    public string Project { get; set; } = "";
    protected override string Label => Project;
    protected override string ToolName => "build_project";
    protected override (string, string) Verbs => ("Building", "Built");
    protected internal override void Fill(string label) => Project = label;
}

public sealed class PlanProposed : Card
{
    protected override string ToolName => "plan_proposed";
    protected override (string, string) Verbs => ("Proposing plan", "Plan ready");
    public override string Render() => "<!--ari-plan-proposed-->";
    protected internal override void Fill(string label) { }
}

public sealed class PersonaEdit : Card
{
    public string ProposalId { get; set; } = "";

    public string Reason  => Proposal?.Reason  ?? "";
    public string OldText => Proposal?.OldText ?? "";
    public string NewText => Proposal?.NewText ?? "";

    // A missing proposal reads as rejected.
    public PersonaProposalStatus Status => Proposal?.Status ?? PersonaProposalStatus.Rejected;

    private PersonaProposal? Proposal => PersonaProposalStore.Find(ProposalId);

    protected override string ToolName => "propose_persona_edit";
    protected override (string, string) Verbs => ("Proposing a persona change", "Persona change proposed");
    public override string Render() => $"<!--ari-persona-edit:{ProposalId}-->";
    protected internal override void Fill(string label) => ProposalId = label;
}

public sealed class ModeSwitch : Card
{
    public string Text { get; set; } = "";
    protected override string Label => Text;
    protected override string ToolName => "mode";
    protected override (string, string) Verbs => ("", "");
    public override string Render() => $"<!--ari-tool-mode:mode:{MarkerEsc(Text)}-->";
    protected internal override void Fill(string label) => Text = label;
}

public abstract class DiffCard : FileCard
{
    public int Added { get; set; }
    public int Removed { get; set; }
    public string? Patch { get; set; }

    public override string Render()
    {
        string diff = "";
        if (Added   > 0)
            diff += $"|+{Added}";
        if (Removed > 0)
            diff += $"|-{Removed}";
        return $"<!--ari-tool-start:{ToolName}:{FileName}{diff}-->";
    }

    // So a Complete diff card re-serialises to the markers it came from.
    public override string ToString()
    {
        if (State != State.Complete)
            return Render();
        string diff = "";
        if (Added   > 0)
            diff += $"|+{Added}";
        if (Removed > 0)
            diff += $"|-{Removed}";
        string patch = string.IsNullOrEmpty(Patch) ? "" : $"|{Patch}";
        return $"<!--ari-tool-start:{ToolName}:{FileName}{diff}-->" +
               $"<!--ari-tool-end:{ToolName}:{FileName}{diff}{patch}--><!--ari-batch-end-->";
    }

    protected internal override void Fill(string label)
    {
        string[] parts = label.Split('|');
        FileName = parts.Length > 0 ? parts[0] : "";
        foreach (string part in parts.Skip(1))
        {
            if      (part.StartsWith('+') && int.TryParse(part[1..], out int add))
                Added = add;
            else if (part.StartsWith('-') && int.TryParse(part[1..], out int del))
                Removed = del;
            else if (part.Length > 0)
                Patch = part;
        }
    }
}

public sealed class Editing : DiffCard
{
    protected override string ToolName => "edit_file";
    protected override (string, string) Verbs => ("Editing", "Edited");
}

public sealed class Writing : DiffCard
{
    protected override string ToolName => "write_file";
    protected override (string, string) Verbs => ("Writing", "Wrote");
}

public sealed class Subthread : ContentBlock
{
    public string ChildKey { get; set; } = "";
    public string Label    { get; set; } = "";

    [JsonPropertyName("blocks")]
    public List<ContentBlock> Blocks { get; set; } = new();

    // The child is never inlined into the parent's stream.
    public override string ToString() => $"<!--ari-subthread:{ChildKey}|{Label}-->";
}
