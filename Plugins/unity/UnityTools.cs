[Tool("unity_install_bridge", "Put ARI's bridge script into a Unity project (Assets/Editor/AriBridge.cs) so you can work in its editor with the unity tool. Unity picks it up the next time it compiles. Ask before installing into someone's project.", Access = ToolAccess.ReadWrite)]
public class UnityInstallBridge : Tool
{
    [Param("The Unity project folder (the one with Assets and ProjectSettings in it), relative to the working folder or absolute. Leave out to use the working folder.", Optional = true)]
    public string Project;

    public override Task<string> Run() => WorksOnDesktop ? InstallOnDesktop() : Task.FromResult(InstallHere());

    private static string Script => AriBridgeSource.Code.Replace("__PORT__", UnityBridge.Port(ScriptPlugin.Get("unity")).ToString());

    private static string Done(bool had) =>
        $"{(had ? "Updated" : "Installed")} the bridge at Assets/Editor/AriBridge.cs. Once Unity has compiled it (switch to the editor if it's open), the unity tool can reach the open scene. Deleting that file disconnects it.";

    private async Task<string> InstallOnDesktop()
    {
        string root = string.IsNullOrWhiteSpace(Project) ? "" : Project.TrimEnd('/', '\\') + "/";
        string version = await DesktopRead(root + "ProjectSettings/ProjectVersion.txt");
        if (version.StartsWith("[Error"))
            return version.Contains("not found", StringComparison.OrdinalIgnoreCase) ? "[Error: that folder on the user's computer isn't a Unity project: it has no ProjectSettings/ProjectVersion.txt.]" : version;
        bool had = !(await DesktopRead(root + "Assets/Editor/AriBridge.cs")).StartsWith("[Error");
        string said = await DesktopWrite(root + "Assets/Editor/AriBridge.cs", Script);
        return said.StartsWith("Successfully") ? Done(had) : said;
    }

    private string InstallHere()
    {
        string root = string.IsNullOrWhiteSpace(Project) ? WorkingFolder : System.IO.Path.IsPathRooted(Project) ? Project : System.IO.Path.Combine(WorkingFolder, Project);
        if (!Directory.Exists(System.IO.Path.Combine(root, "Assets")) || !Directory.Exists(System.IO.Path.Combine(root, "ProjectSettings")))
            throw new ToolArgException($"{root} isn't a Unity project: it needs Assets and ProjectSettings folders.");
        string target = System.IO.Path.Combine(root, "Assets", "Editor", "AriBridge.cs");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
        bool had = File.Exists(target);
        File.WriteAllText(target, Script);
        return Done(had);
    }
}

[Tool("unity", "Work in the Unity editor that has the bridge installed. Actions: status; hierarchy (the open scene's objects and their components); inspect (path: every field of every component on one object); " +
               "set (path, component, field, value: change one field, the same as editing it in the Inspector, and it can be undone in Unity); add (path, component: put a component or one of the project's scripts on an object; write the script and refresh first); remove (path, component, or missing for a script that no longer exists); select (path: select and frame it in the Scene view); " +
               "play, stop, pause; save (the open scenes); refresh (reimport changed assets and recompile scripts, then say what doesn't compile; do this after changing a script); menu (item, e.g. GameObject/Create Empty); console (recent log lines, errors with their stack); " +
               "capture (view: game or scene; you see the picture, and it is saved in unity_captures). Paths look like Player/Camera. Look before you change, and tell the person what you changed.", Access = ToolAccess.ReadWrite)]
public class UnityTool : Tool
{
    [Param("status, hierarchy, inspect, set, add, remove, select, play, stop, pause, save, refresh, menu, console, clear_console or capture.")]
    public string Action;

    [Param("The object's path in the scene, e.g. Player/Camera (inspect, set, add, remove, select).", Optional = true)]
    public string Path;

    [Param("For set, add and remove: the component's type name, e.g. Transform, Light, PlayerController.", Optional = true)]
    public string Component;

    [Param("For set: the field as inspect shows it, e.g. m_LocalPosition, m_Intensity, speed.", Optional = true)]
    public string Field;

    [Param("For set: the new value. Numbers, true/false, text, an enum's name, a vector as 1,2,3, a rotation as euler angles 0,90,0, a colour as #FF8800.", Optional = true)]
    public string Value;

    [Param("For menu: the menu item's full path.", Optional = true)]
    public string Item;

    [Param("For capture: game (default) or scene.", Optional = true)]
    public string View;

    [Param("For hierarchy: how many levels deep to list (default 4). For console: how many lines (default 40).", Optional = true)]
    public int? Count;

    // In a chat linked to the desktop app the editor is on the user's computer, never on this one.
    private async Task<string> Ask(ScriptPlugin plugin, string action, Dictionary<string, string> args)
    {
        if (!WorksOnDesktop)
            return UnityBridge.Ask(plugin, action, args);
        string said = await DesktopRequest(UnityBridge.Port(plugin), $"{action}?{UnityBridge.Query(args)}");
        return said.StartsWith("[Error: Nothing is listening") ? UnityBridge.NOT_ANSWERING : said;
    }

    public override async Task<string> Run()
    {
        var plugin = ScriptPlugin.Get("unity");
        string action = (Action ?? "").Trim().ToLowerInvariant();
        var args = new Dictionary<string, string>
        {
            ["path"] = Path, ["component"] = Component, ["field"] = Field, ["value"] = Value, ["item"] = Item, ["view"] = View,
            ["depth"] = action == "hierarchy" ? Count?.ToString() : null, ["lines"] = action == "console" ? Count?.ToString() : null,
        };
        if (action == "capture")
        {
            // Unity turns a relative path into one inside its own project, wherever that is on the user's computer.
            string folder = WorksOnDesktop ? "unity_captures" : System.IO.Path.Combine(WorkingFolder, "unity_captures");
            args["file"] = System.IO.Path.Combine(folder, $"{(View == "scene" ? "scene" : "game")}_{DateTime.Now:HHmmss}.png");
            string said = await Ask(plugin, action, args);
            return Failed(said) ? said : await Seen(said);
        }
        string answer = await Ask(plugin, action, args);
        return Failed(answer) ? answer : action switch
        {
            "refresh" => await Settled(plugin, status => !status.Contains(", compiling")) is { } after ? "Refreshed. " + (after.Contains("don't compile") ? after : "Everything compiles. " + after) : STILL_BUSY,
            "play"    => await Settled(plugin, status => status.Contains(", playing")) is { } running ? "Playing. " + running : STILL_BUSY,
            "stop"    => await Settled(plugin, status => status.Contains(", editing")) is { } ended ? "Stopped. " + ended : STILL_BUSY,
            _         => answer,
        };
    }

    private const string STILL_BUSY = "Unity is still busy after a minute and a half. Ask for status in a moment.";
    private static bool Failed(string said) => said.StartsWith("Error") || said.StartsWith("[Error");

    // Unity compiles and changes mode after it has answered, and stops answering while it reloads. Asked straight away, the console was still
    // empty and a picture showed the game before it had started.
    private async Task<string> Settled(ScriptPlugin plugin, Func<string, bool> ready)
    {
        for (DateTime end = DateTime.UtcNow.AddSeconds(90); DateTime.UtcNow < end;)
        {
            await Task.Delay(1500, Cancelled);
            string status = await Ask(plugin, "status", new());
            if (!Failed(status) && ready(status))
                return status;
        }
        return null;
    }

    private async Task<string> Seen(string said)
    {
        string file = said[(said.LastIndexOf(" to ") + 4)..].TrimEnd('.');
        try { return ReturnImage(WorksOnDesktop ? await DesktopReadBytes(file) : await File.ReadAllBytesAsync(file, Cancelled), "image/png", said); }
        catch (IOException e) { return said + " The picture couldn't be opened: " + e.Message; }
    }
}
