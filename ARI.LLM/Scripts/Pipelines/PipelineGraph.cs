using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ARI.LLM;

internal sealed class PipelineGraph
{
    /// <param name="Type">start, end, agent (a named agent), pipeline (another pipeline run as a single step).</param>
    /// <param name="OnError">If set and this node fails, the pipeline carries on with this text as the node's output instead of failing.</param>
    /// <param name="ThreadCode">An agent step with a code keeps its own sub-thread under the chat, found again by that code on every message, so it remembers what it did before.</param>
    internal enum NodeType { Unsupported, Start, End, Agent, Pipeline }

    // TypeText keeps what the file said, so an unsupported step can be named.
    internal sealed record Node(string Id, NodeType Type, string? Agent, string? Pipeline = null, string? OnError = null, string? ThreadCode = null, string TypeText = "");

    internal sealed record Env(Func<string, string[]?> PortsOf, Func<string, PipelineGraph?> PipelineById);
    /// <param name="FromPort">Which output of the source the wire leaves from. Only START has more than one: "history" and "message".</param>
    /// <param name="MaxRounds">On a pathway wire (one leaving an agent's pathway tool, such as Fail): how many times it may be taken in one turn.</param>
    internal sealed record Edge(string From, string To, string Port, bool Stream, string FromPort = START_HISTORY, int MaxRounds = 2);

    /// <summary>A wire leaving one of an agent's pathway tools (Pass, Fail…) rather than its plain output. These may point back
    /// to an earlier agent, so they are not part of the run order: the review loop takes them inside the reply's turn.</summary>
    internal bool IsPathway(Edge e) =>
        Nodes.FirstOrDefault(n => n.Id == e.From)?.Type == NodeType.Agent
        && !(e.FromPort is START_HISTORY or StartMessage or "output" or "");

    internal string       Id    { get; init; } = "";
    internal string       Name  { get; init; } = "";
    // Default is never hidden, since every thread starts on it.
    internal bool Hidden { get; init; }
    internal List<Node> Nodes { get; init; } = new();
    internal List<Edge> Edges { get; init; } = new();

    internal const string START_ID = "start";
    internal const string END_ID = "end";

    /// <summary>The two things every pipeline starts with: the conversation so far, and (separately) the user's latest message.</summary>
    internal const string START_HISTORY = "history", StartMessage = "message";

    /// <summary>The built-in agents that can sit in a graph, and the input ports each one has. "history" is the START output.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> BuiltInPorts = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Memory"]   = ["history"],
        ["Dialogue"] = ["history", "memories", "critique"],
        ["Coder"]    = ["history", "critique"],
        ["Talking"]  = ["history", "memories"],
    };

    internal static readonly IReadOnlyDictionary<string, string[]> OptionalPorts = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Dialogue"] = ["memories"],
    };

    internal static bool IsOptional(string agent, string port) =>
        // Everything else Dialogue takes is optional.
        agent.Equals("Dialogue", StringComparison.OrdinalIgnoreCase) ? !port.Equals("history", StringComparison.OrdinalIgnoreCase)
            : OptionalPorts.TryGetValue(agent, out string[]? o) && o.Contains(port, StringComparer.OrdinalIgnoreCase);

    /// <summary>The pipeline ARI ships and always has: recall memories, then reply with them. <paramref name="withMemory"/> false
    /// gives the same without the recall step, for an install that has no Memory agent.</summary>
    internal static PipelineGraph BuiltInDefault(bool withMemory)
    {
        List<Node> nodes = [new(START_ID, NodeType.Start, null), new("dia", NodeType.Agent, "Dialogue"), new(END_ID, NodeType.End, null)];
        List<Edge> edges = [new(START_ID, "dia", "history", false), new("dia", END_ID, "stream", true)];
        if (withMemory)
        {
            // If it fails, Dialogue still answers and says it couldn't remember.
            nodes.Insert(1, new Node("mem", NodeType.Agent, "Memory", OnError: MEMORY_UNAVAILABLE_TEXT, ThreadCode: "memory"));
            edges.Insert(0, new Edge(START_ID, "mem", "history", false));
            edges.Insert(2, new Edge("mem", "dia", "memories", false));
        }
        return new PipelineGraph { Id = DEFAULT_ID, Name = "Default", Nodes = nodes, Edges = edges };
    }

    internal const string DEFAULT_ID = "default", MemoryId = "memory";

    // So it can say so instead of answering as if it knew.
    internal const string MEMORY_UNAVAILABLE_TEXT = "Memory recall is unavailable right now — the memory server appears to be offline. Tell the user at the start of your response that you cannot access your memories at the moment and that your answer may be inaccurate or incomplete as a result. Then respond as best you can.";

    // Builds before this had Memory as a sub-pipeline.
    internal static bool UpgradeLegacyDefault(JsonObject root)
    {
        if (root["pipelines"] is not JsonArray list)
            return false;
        JsonObject? def = list.OfType<JsonObject>().FirstOrDefault(p => p["id"]?.GetValue<string>() == DEFAULT_ID);
        if (def?["nodes"] is not JsonArray nodes || def["edges"] is not JsonArray edges)
            return false;
        JsonObject? mem = nodes.OfType<JsonObject>().FirstOrDefault(n => n["type"]?.GetValue<string>() == "pipeline" && n["pipeline"]?.GetValue<string>() == MemoryId);
        if (mem is null)
            return false;
        string memId = mem["id"]!.GetValue<string>();
        mem.Remove("pipeline");
        mem["type"] = "agent";
        mem["agent"] = "Memory";
        mem["thread"] = "memory";
        mem["onError"] = MEMORY_UNAVAILABLE_TEXT;
        foreach (JsonNode? e in edges.Where(e => e?["to"]?.GetValue<string>() == memId).ToList()) edges.Remove(e);
        edges.Add(new JsonObject { ["from"] = START_ID, ["to"] = memId, ["port"] = "history", ["mode"] = "complete", ["fromPort"] = START_HISTORY });
        return true;
    }

    internal const string WALK_ID = "memory-walk", WalkChatId = "walker-chat";
    internal const string CODE_ID = "code", TalkId = "talk";
    internal static readonly string[] ShippedIds = [CODE_ID, TalkId];
    internal static readonly string[] StepOnlyIds = [];
    internal const string SHIPPED_JSON = """
        { "pipelines": [
          { "id": "code", "name": "Code", "hidden": true,
            "nodes": [ { "id": "start", "type": "start", "x": 20, "y": 143 }, { "id": "coder", "type": "agent", "agent": "Coder", "x": 300, "y": 110 }, { "id": "end", "type": "end", "x": 700, "y": 143 } ],
            "edges": [ { "from": "start", "to": "coder", "port": "history", "mode": "complete" }, { "from": "coder", "to": "end", "port": "stream", "mode": "stream" } ] },
          { "id": "talk", "name": "Talk", "hidden": true,
            "nodes": [ { "id": "start", "type": "start", "x": 20, "y": 143 }, { "id": "mem", "type": "agent", "agent": "Memory", "x": 260, "y": 20 }, { "id": "talk", "type": "agent", "agent": "Talking", "x": 520, "y": 110 }, { "id": "end", "type": "end", "x": 860, "y": 143 } ],
            "edges": [ { "from": "start", "to": "mem", "port": "history", "mode": "complete" }, { "from": "start", "to": "talk", "port": "history", "mode": "complete" }, { "from": "mem", "to": "talk", "port": "memories", "mode": "complete" }, { "from": "talk", "to": "end", "port": "stream", "mode": "stream" } ] }
        ] }
        """;

    internal static readonly string[] ImplicitTokens = ["message", "since", "starting", "audience", "attempt", "max_attempts", "attempt_log", "seconds_since_reply", "changes", "conventions"];

    private static readonly Regex tokenRx = new(@"\{(\w+)\}", RegexOptions.Compiled);

    internal static IReadOnlyList<string> PromptTokens(string prompt) =>
        tokenRx.Matches(prompt).Select(m => m.Groups[1].Value)
            .Where(t => !ImplicitTokens.Contains(t, StringComparer.OrdinalIgnoreCase)).Distinct().ToList();

    internal static bool RemoveMissingAgents(JsonObject data, Func<string, bool> exists)
    {
        bool changed = false;
        if (data["pipelines"] is not JsonArray list)
            return false;
        foreach (JsonObject pipeline in list.OfType<JsonObject>())
        {
            if (pipeline["nodes"] is not JsonArray nodes || pipeline["edges"] is not JsonArray edges)
                continue;
            HashSet<string> gone = nodes.OfType<JsonObject>()
                .Where(n => n["type"]?.GetValue<string>() == "agent" && n["agent"]?.GetValue<string>() is { Length: > 0 } a && !exists(a))
                .Select(n => n["id"]!.GetValue<string>()).ToHashSet();
            if (gone.Count == 0)
                continue;
            foreach (JsonNode? n in nodes.ToList()) if (gone.Contains(n!["id"]!.GetValue<string>())) nodes.Remove(n);
            foreach (JsonNode? e in edges.ToList()) if (gone.Contains(e!["from"]!.GetValue<string>()) || gone.Contains(e["to"]!.GetValue<string>())) edges.Remove(e);
            changed = true;
        }
        return changed;
    }

    internal static string Fill(string prompt, IReadOnlyDictionary<string, string> values) =>
        tokenRx.Replace(prompt, m => values.TryGetValue(m.Groups[1].Value, out string? v) ? v : m.Value);

    internal static List<PipelineGraph> ParseAll(JsonElement root)
    {
        List<PipelineGraph> result = new();
        if (!root.TryGetProperty("pipelines", out JsonElement arr) && !root.TryGetProperty("Pipelines", out arr))
            return result;
        foreach (JsonElement p in arr.EnumerateArray())
        {
            List<Node> nodes = new();
            List<Edge> edges = new();
            if (p.TryGetProperty("nodes", out JsonElement ns))
                foreach (JsonElement n in ns.EnumerateArray())
                    nodes.Add(new Node(Str(n, "id"), TypeOf(Str(n, "type")), n.TryGetProperty("agent", out JsonElement a) ? a.GetString() : null,
                        n.TryGetProperty("pipeline", out JsonElement sp) ? sp.GetString() : null,
                        n.TryGetProperty("onError", out JsonElement oe) && oe.ValueKind == JsonValueKind.String ? (oe.GetString() == "@memory-unavailable" ? MEMORY_UNAVAILABLE_TEXT : oe.GetString()) : null,
                        n.TryGetProperty("thread", out JsonElement tc) && tc.ValueKind == JsonValueKind.String && tc.GetString() is { Length: > 0 } code ? code : null,
                        Str(n, "type")));
            if (p.TryGetProperty("edges", out JsonElement es))
                foreach (JsonElement e in es.EnumerateArray())
                    edges.Add(new Edge(Str(e, "from"), Str(e, "to"), Str(e, "port"), e.TryGetProperty("mode", out JsonElement m) && m.GetString() == "stream",
                        Str(e, "fromPort") is { Length: > 0 } fp ? fp : START_HISTORY,
                        e.TryGetProperty("maxRounds", out JsonElement mr) && mr.TryGetInt32(out int mri) ? Math.Clamp(mri, 1, 10) : 2));
            result.Add(new PipelineGraph { Id = Str(p, "id"), Name = Str(p, "name"), Nodes = nodes, Edges = edges,
                Hidden = p.TryGetProperty("hidden", out JsonElement hid) && hid.ValueKind == JsonValueKind.True });
        }
        return result;
    }

    // Matched by name only: Enum.TryParse would also accept "1".
    private static NodeType TypeOf(string text) =>
        Enum.GetValues<NodeType>().FirstOrDefault(t => t != NodeType.Unsupported && t.ToString().Equals(text, StringComparison.OrdinalIgnoreCase));

    private static string Str(JsonElement el, string name) => el.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    internal List<string> Validate(Env env, bool asSub = false, HashSet<string>? chain = null)
    {
        List<string> problems = new();
        chain = new HashSet<string>(chain ?? [], StringComparer.OrdinalIgnoreCase) { Id };
        Node? end = Nodes.FirstOrDefault(n => n.Type == NodeType.End);
        if (Nodes.FirstOrDefault(n => n.Type == NodeType.Start) is null)
            problems.Add("There is no START node.");
        if (end is null)
        {
            problems.Add("There is no END node.");
            return problems;
        }

        foreach (Edge e in Edges.Where(e => Nodes.Any(n => n.Id == e.From && n.Type == NodeType.Start)))
            if (!e.FromPort.Equals(START_HISTORY, StringComparison.OrdinalIgnoreCase) && !e.FromPort.Equals(StartMessage, StringComparison.OrdinalIgnoreCase))
                problems.Add($"START has no '{e.FromPort}' output (it has {START_HISTORY} and {StartMessage}).");

        IEnumerable<Edge> intoEnd = Edges.Where(e => e.To == end.Id && !IsPathway(e));
        if (intoEnd.Count() != 1)
            problems.Add(intoEnd.Any() ? "END can only take one source." : "Nothing is connected to END.");

        foreach (Node n in Nodes.Where(n => n.Type == NodeType.Agent))
        {
            string[]? ports = n.Agent is null ? null : env.PortsOf(n.Agent);
            if (ports is null) { problems.Add($"Agent '{n.Agent}' is not loaded (is it switched off?)."); continue; }
            foreach (string port in ports.Where(port => !IsOptional(n.Agent!, port)))
                if (!Edges.Any(e => e.To == n.Id && e.Port.Equals(port, StringComparison.OrdinalIgnoreCase)))
                    problems.Add($"{n.Agent}: {{{port}}} has nothing wired in.");
        }

        // It writes straight into the user's thread, so it has to be the last step.
        string? replyId = intoEnd.FirstOrDefault()?.From;
        foreach (Node n in Nodes.Where(n => n.Type == NodeType.Agent && n.Agent!.Equals("Dialogue", StringComparison.OrdinalIgnoreCase) && n.Id != replyId))
            problems.Add("The built-in Dialogue agent must be the one connected to END.");

        // What feeds END is written into the user's thread.
        if (!asSub && Nodes.FirstOrDefault(n => n.Id == replyId) is { } feeder)
        {
            if (feeder.Type is NodeType.Pipeline)
                problems.Add("A sub-pipeline can't be the one connected to END; end with an agent that writes the reply.");
            else if (feeder.Type == NodeType.Agent && feeder.Agent!.Equals("Memory", StringComparison.OrdinalIgnoreCase))
                problems.Add("Memory finds notes but can't write a reply; connect an agent that does to END.");
        }
        if (asSub)
            foreach (Node n in Nodes.Where(n => n.Type == NodeType.Agent && n.Agent!.Equals("Dialogue", StringComparison.OrdinalIgnoreCase)))
                problems.Add("The built-in Dialogue agent can't be used inside a sub-pipeline.");
        foreach (Node n in Nodes.Where(n => n.Type == NodeType.Pipeline))
        {
            PipelineGraph? sub = n.Pipeline is null ? null : env.PipelineById(n.Pipeline);
            if (sub is null) { problems.Add($"Pipeline '{n.Pipeline}' doesn't exist."); continue; }
            if (chain.Contains(sub.Id)) { problems.Add($"Pipeline '{sub.Name}' ends up running itself."); continue; }
            foreach (string inner in sub.Validate(env, asSub: true, chain))
                problems.Add($"In '{sub.Name}': {inner}");
        }

        foreach (Node n in Nodes.Where(n => n.Type == NodeType.Unsupported))
            problems.Add($"A '{n.TypeText}' step isn't supported any more; remove it.");

        // Two agents can't share one sub-thread.
        foreach (IGrouping<string, Node> sharing in Nodes.Where(n => n.Type == NodeType.Agent && n.ThreadCode is not null).GroupBy(n => n.ThreadCode!, StringComparer.OrdinalIgnoreCase))
        {
            string[] owners = sharing.Select(n => n.Agent!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (owners.Length > 1) problems.Add($"The sub-thread code '{sharing.Key}' is used by {string.Join(" and ", owners)}; each agent needs its own.");
        }

        foreach (Edge e in Edges.Where(IsPathway))
        {
            Node? from = Nodes.FirstOrDefault(n => n.Id == e.From), to = Nodes.FirstOrDefault(n => n.Id == e.To);
            if (to?.Type != NodeType.Agent) problems.Add($"{from?.Agent}: its {e.FromPort} pathway has to lead to an agent.");
        }
        // Coder and Talking only work inside their own pipelines.
        bool isCode = Id.Equals(CODE_ID, StringComparison.OrdinalIgnoreCase), isTalk = Id.Equals(TalkId, StringComparison.OrdinalIgnoreCase);
        foreach (Node n in Nodes.Where(n => n.Type == NodeType.Agent))
        {
            if (n.Agent!.Equals("Coder", StringComparison.OrdinalIgnoreCase) && !isCode)
                problems.Add("The Coder agent only works in the Code pipeline.");
            if (n.Agent!.Equals("Talking", StringComparison.OrdinalIgnoreCase) && !isTalk)
                problems.Add("The Talking agent only works in the Talk pipeline.");
        }
        if (isCode && !Nodes.Any(n => n.Agent?.Equals("Coder", StringComparison.OrdinalIgnoreCase) == true))
            problems.Add("The Code pipeline needs its Coder.");
        if (isTalk && !Nodes.Any(n => n.Agent?.Equals("Talking", StringComparison.OrdinalIgnoreCase) == true))
            problems.Add("The Talk pipeline needs its Talking agent.");
        if (isTalk && Edges.Any(IsPathway))
            problems.Add("Talk replies are spoken as they are written, so they can't loop back for review.");
        if (Order() is null)
            problems.Add("The pipeline loops back on itself without going through a pathway tool (only a reviewer's pathway, such as Fail, may lead back).");
        return problems;
    }

    internal List<List<Node>>? Order()
    {
        HashSet<string> done = new() { START_ID };
        foreach (Node n in Nodes.Where(n => n.Type == NodeType.Start)) done.Add(n.Id);
        List<Node> left = Nodes.Where(n => n.Type is NodeType.Agent or NodeType.Pipeline).ToList();
        List<List<Node>> waves = new();
        while (left.Count > 0)
        {
            List<Node> wave = left.Where(n => Edges.Where(e => e.To == n.Id && !IsPathway(e)).All(e => done.Contains(e.From))).ToList();
            if (wave.Count == 0)
                return null;
            wave.ForEach(n => done.Add(n.Id));
            left.RemoveAll(wave.Contains);
            waves.Add(wave);
        }
        return waves;
    }
}
