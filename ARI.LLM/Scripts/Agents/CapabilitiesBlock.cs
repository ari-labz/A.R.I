using System.Text;

namespace ARI.LLM;

// Generated from what is actually switched on, so it never claims what isn't there.
internal static class CapabilitiesBlock
{
    private const int BLURB_LENGTH = 100;

    internal static string For(Thread thread)
    {
        bool owner = !thread.IsGuarded;
        bool conversation = thread.Pipeline == ThreadPipeline.Dialogue && !thread.Internal;
        StringBuilder sb = new();

        List<string> ready = ToolRegistry.PinnedNames().Where(thread.tools.ContainsKey).ToList();
        if (ready.Count > 0)
            sb.AppendLine($"You already have these tools in hand, no loading needed: {string.Join(", ", ready)}.");

        if (conversation)
            AppendMap(sb, thread, owner);
        else
        {
            int others = ToolFactories.AllNames().Count(n => !thread.tools.ContainsKey(n) && ToolRegistry.IsEnabled(n));
            if (others > 0)
                sb.AppendLine($"There are about {others} more. Call tool_search with what you want to do when a job needs something you don't have.");
        }

        if (owner && ToolRegistry.IsEnabled("write_tool"))
            sb.AppendLine("You can write tools for yourself (tool_docs, then write_tool): if a job needs a capability that doesn't exist, build it, test it with test_tool, and use it.");
        if (owner && ToolRegistry.IsEnabled("run_code"))
            sb.AppendLine("For a real job: plan multi-step work with todo; use tools instead of guessing or memory (run_code for calculations beyond mental arithmetic, shell to run things, read_document for documents, " +
                          "browser to search the web, look things up inside a site and read what you find); on an error, fix the cause and retry before giving up; check your work (run it, open it, screenshot it) before saying it's done.");
        if (conversation && thread.IsAdminChat && ToolRegistry.IsEnabled("browser"))
        {
            // The wording never depends on what is loaded, or loading the browser would make the model re-read the whole prompt.
            bool canSearch = thread.tools.Keys.Any(WebRoles.IsSearch);
            sb.AppendLine("You have your own web browser (tool browser; request_tools with browser_tools loads it): with it you search the web, search inside one site, and open, click through and read pages as a person would. " +
                          (canSearch ? "search_web with fetch_page is quicker for a plain lookup. Use your browser when you're asked to, when search_web is blocked or finds too little, when a page won't read, or when one site is the right place to look."
                                     : "It is how you look things up, so use it whenever you need a fact you don't know."));
        }
        if (conversation)
            sb.AppendLine("Decide for yourself where an answer comes from; nobody should have to tell you to look something up, and don't ask whether you should. " +
                          "About the people you know, their projects or what was said before: your memory. It is no source for facts about the wider world, so don't take one from there. " +
                          "Settled general knowledge, simple sums, opinions and chat: just answer. " +
                          "Anything that changes (versions, prices, news, opening times, who holds a post) or that you only half know (what a particular setting, flag or function does, exact figures, " +
                          "less famous people, places and products): search the web first, even when you feel sure, because your training is out of date and a confident guess is worse than a quick look. " +
                          "Give figures and names exactly as the page has them.");
        if (owner && ToolRegistry.IsEnabled("list_chats"))
            sb.AppendLine("If you feel you're missing context, list_chats and read_chat show your other recent conversations.");

        if (conversation && thread.Medium != ThreadMedium.Channel)
            sb.AppendLine(owner
                ? $"Where you run, read from the machine just now (this beats anything a memory says): {MachineFacts.Line}. A path under {MachineFacts.Home} is on this machine and your tools can open it, so try. " +
                  "The owner may be talking to you from another device, like a phone: a file only on that device needs attaching to the chat, and you give files back with deliver_file."
                : "Your files and commands are on the server you run on, not on the user's own computer or phone. You can't open a file from their device: they upload it into the chat, " +
                  "and you give them yours with deliver_file. If they mention a file on their desktop, ask them to attach it.");
        if (conversation)
            sb.AppendLine("Memories about what you can or can't do, or what machine you're on, may be out of date: the tools listed here are the truth. If a memory says you can't but a tool says you can, use the tool.");

        if (conversation)
            sb.AppendLine("Can and can't: if your tools, code you run, or a tool you write can do it, do it, fixing errors yourself; don't refuse what a generic assistant couldn't do. " +
                          "If nothing here can, say so in a sentence or two with the closest thing you can do. Something none of your tools reach (a bank balance, someone's phone, " +
                          "an account you aren't connected to): say you have no connection to it. Never pretend or invent a result. After several failed approaches, stop, say what you tried and ask.");

        if (owner)
        {
            List<(string Name, string Description)> skills = SkillStore.All();
            if (skills.Count > 0)
            {
                sb.AppendLine("Skills you've saved for yourself (read one with read_skill before starting that kind of job):");
                foreach ((string Name, string Description) s in skills.Take(40))
                    sb.AppendLine($"- {s.Name}: {s.Description}");
            }
            else if (ToolRegistry.IsEnabled("write_skill"))
                sb.AppendLine("When you work out how to do something worth repeating, save the steps with write_skill so next time you can read them instead of starting again.");
        }
        return sb.ToString().TrimEnd();
    }

    internal static string Overview(Thread thread)
    {
        StringBuilder sb = new();
        AppendMap(sb, thread, !thread.IsGuarded);
        return sb.ToString().TrimEnd();
    }

    private static void AppendMap(StringBuilder sb, Thread thread, bool owner)
    {
        List<string> lines = new();
        foreach (string group in ToolGroups.AllNames().OrderBy(g => g, StringComparer.OrdinalIgnoreCase))
        {
            if (!ToolGroups.TryGet(group, out ToolGroupDef def))
                continue;
            List<string> names = def.Tools.Where(n => !ToolRegistry.IsPinned(n) && !ToolFactories.Withheld(n, thread) && ToolFactories.TryBuild(n, thread, out _)).ToList();
            if (names.Count > 0)
                lines.Add($"- {group}: {Blurb(def.Description)} [{string.Join(", ", names)}]");
        }
        HashSet<string> grouped = ToolGroups.AllGroupedToolNames();
        List<string> loose = ToolFactories.AllNames()
            .Where(n => !grouped.Contains(n) && !ToolRegistry.IsPinned(n) && !ToolFactories.Withheld(n, thread) && ToolFactories.TryBuild(n, thread, out _))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        if (loose.Count > 0)
            lines.Add($"- other tools: {string.Join(", ", loose)}");

        if (lines.Count > 0)
        {
            sb.AppendLine("More you can load when a job needs it. Call tool_search with what you want to do (\"read a pdf\", \"resize a picture\", \"run a command on another machine\"), or request_tools with a group name:");
            foreach (string l in lines)
                sb.AppendLine(l);
        }

        if (!owner)
            return;
        Dictionary<string, List<string>> off = new();
        List<string> disabled = new();
        foreach (string n in ToolFactories.AllNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (ToolFactories.Withheld(n, thread))
                continue;
            // Told a search plugin was off, she took it that she couldn't search, though her browser can.
            if (WebRoles.IsSearch(n) && thread.tools.ContainsKey("browser"))
                continue;
            if (!ToolRegistry.IsEnabled(n))
            {
                disabled.Add(n);
                continue;
            }
            if (ToolFactories.TryBuild(n, thread, out _))
                continue;
            string reason = ToolFactories.UnavailableReason(n, thread);
            if (!off.TryGetValue(reason, out List<string>? list))
                off[reason] = list = new();
            list.Add(n);
        }
        if (off.Count > 0)
        {
            sb.AppendLine("These exist but can't be used in this conversation right now. If the user asks for one, say what it needs:");
            foreach ((string? reason, List<string>? names) in off)
                sb.AppendLine($"- {reason}: {string.Join(", ", names.Take(12))}");
        }
        if (disabled.Count > 0)
            sb.AppendLine($"Switched off by the owner in the control panel: {string.Join(", ", disabled.Take(20))}.");
    }

    private static string Blurb(string description)
    {
        string first = description.Split(". ", 2)[0].Trim().TrimEnd('.');
        if (first.Length <= BLURB_LENGTH)
            return first;
        int cut = first.LastIndexOf(' ', BLURB_LENGTH);
        return first[..(cut > 40 ? cut : BLURB_LENGTH)] + "…";
    }
}

// Read once at start-up.
internal static class MachineFacts
{
    internal static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static readonly string Line = Build();

    private static string Build()
    {
        string chip = OperatingSystem.IsMacOS() ? Sysctl("machdep.cpu.brand_string") : "";
        string model = OperatingSystem.IsMacOS() ? Sysctl("hw.model") : "";
        double ramGb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024d / 1024d / 1024d;
        string os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
        return $"{Environment.MachineName}{(model.Length > 0 ? $" ({model})" : "")}, {(chip.Length > 0 ? chip + ", " : "")}{Math.Round(ramGb)} GB memory, {os}, as user {Environment.UserName}";
    }

    private static string Sysctl(string key)
    {
        try
        {
            using System.Diagnostics.Process p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sysctl", $"-n {key}") { RedirectStandardOutput = true, UseShellExecute = false })!;
            string v = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            return v;
        }
        catch { return ""; }
    }
}
