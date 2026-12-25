namespace ARI.Common;

public interface ILLMModule
{
    Task NotifyOwner(string text);

    Task StopAllServersAsync();
    Task RestartAllServersAsync();
    bool AssignAgentServer(string agentName, string serverName);
    bool AssignAgentSlot(string agentName, string? slotName);
    bool IsIdle { get; }

    // Background walks wait for this so they don't land mid-conversation.
    bool ConversationActive { get; }

    bool DreamingEnabled { get; set; }

    // context is the private briefing behind the reminder and is never shown to the user directly.
    Task FireReminderAsync(string prompt, string context, string title, CancellationToken ct = default);
}

public interface IVoiceModule
{
    bool    IsReady      { get; }
    string? ActiveModel  { get; }
    string  ActiveEngine { get; }
    Task<byte[]> Synthesise(string text, CancellationToken ct = default);
    Task<byte[]> Synthesise(string text, Dictionary<string, object>? engineParams, CancellationToken ct = default);
    // WAVs to play back to back, as they are made. An engine that can't stream gives the whole line as one.
    IAsyncEnumerable<byte[]> SynthesiseStream(string text, CancellationToken ct = default);
    (float speed, float pauseScale) GetVoiceSettings();
    void SetVoiceSettings(float speed, float pauseScale);
    void Speak(string text);
    IReadOnlyList<EngineParameter> GetEngineParameters();
    Task SwitchEngine(string engine, string modelName, CancellationToken ct = default);
}

public interface IVoiceSynthesisModule
{
    bool IsSetupComplete { get; }
}

public interface IBrainModule { }

public interface IImageGenModule
{
    bool IsReady { get; }
    Task<byte[]> GenerateAsync(
        string   prompt,
        string   negativePrompt     = "",
        string   checkpointFilename = "",
        int?     steps              = null,
        int?     width              = null,
        int?     height             = null,
        long     seed               = -1,
        string[] referenceImages    = default!,
        float    denoise            = 1.0f,
        CancellationToken ct        = default);
    void Shutdown();
}

public enum RecurrenceFrequency { None, Daily, Weekly, Monthly, Yearly }

// DaysOfWeek only applies to Weekly; Until and Count are independent, and whichever is reached first ends it.
public record Recurrence(
    RecurrenceFrequency Frequency,
    int Interval = 1,
    IReadOnlyList<DayOfWeek>? DaysOfWeek = null,
    DateTime? Until = null,
    int? Count = null);

public record CalendarEventSummary(long Id, string Title, string? Notes, DateTime Start, DateTime End, bool IsWholeDay, Recurrence? Recurrence, int? RemindBeforeMinutes = null);

public record ReminderSummary(long Id, string Title, string? Notes, DateTime TriggerTime, string Prompt, string? Context, Recurrence? Recurrence);

public interface ICalendarModule
{
    long CreateEvent(string title, DateTime start, DateTime end, bool isWholeDay, string? notes, Recurrence? recurrence, int? remindBeforeMinutes = null);

    long CreateReminder(string title, DateTime triggerTime, string prompt, string? context, string? notes, Recurrence? recurrence);

    // A negative days looks back instead of ahead, so one method covers "next N days" and "last N days".
    IReadOnlyList<CalendarEventSummary> ListEvents(int days);

    IReadOnlyList<ReminderSummary> ListReminders(int days);

    IReadOnlyList<CalendarEventSummary> ListEventsInRange(DateTime start, DateTime end);

    IReadOnlyList<ReminderSummary> ListRemindersInRange(DateTime start, DateTime end);

    CalendarEventSummary? GetEvent(long id);

    ReminderSummary? GetReminder(long id);

    bool UpdateEvent(long id, string title, DateTime start, DateTime end, bool isWholeDay, string? notes, Recurrence? recurrence, int? remindBeforeMinutes = null);

    bool UpdateReminder(long id, string title, DateTime triggerTime, string prompt, string? context, string? notes, Recurrence? recurrence);

    bool DeleteEntry(long id);
}

// Someone with an account here.
public sealed record Person(string Id, string Name, string Username);

public interface IWebPushModule
{
    string VapidPublicKey { get; }

    void AddSubscription(string endpoint, string p256dh, string auth, int userId, bool isAdmin, string device = "");

    void RemoveSubscription(string endpoint, int userId);

    // A null ownerUserId sends nothing: an ownerless thread has nobody to notify. A shared tag replaces the older notification.
    Task SendPushNotification(string text, string? url = null, string? title = null, string? ownerUserId = null, string? tag = null);

    // The device says a notification is on its screen, so the log shows which ones arrived and how long they took.
    void Shown(string id);

    // Marked urgent and dropped by the push service once ringSeconds are up, so a call never arrives late. False when no device accepted it.
    Task<bool> SendCall(string ownerUserId, string threadKey, string token, string tag, int ringSeconds, string? device = null);

    // What each of their devices is called, e.g. "iPhone".
    IReadOnlyList<string> DevicesOf(string ownerUserId);

    // Removes the notification with this tag from the owner's devices (the chat was read elsewhere).
    Task ClearPushNotification(string tag, string? ownerUserId);
}

public interface IListenerModule
{
    bool IsReady { get; }
    string? WhisperUrl { get; }
}

// Lets ARI.API start and stop modules built by ARI.Core without the two referencing each other. LLM and API stay restart-only:
// the panel asking is served by API, which depends on LLM.
public interface IModuleLifecycle
{
    // Returns null on success, otherwise why it couldn't be done without a restart.
    Task<string?> StartModule(string key);

    Task<string?> StopModule(string key);
}

public static class Modules
{
    public static ILLMModule? Llm { get; set; }
    public static IVoiceModule? Voice { get; set; }
    public static IVoiceSynthesisModule? VoiceSynthesis { get; set; }
    public static IBrainModule? Brain { get; set; }
    public static IListenerModule? Listener { get; set; }
    public static IWebPushModule? WebPush { get; set; }
    // Everyone with an account, so a tool can find someone by name without knowing about sign-in.
    public static Func<IReadOnlyList<Person>>? People { get; set; }
    public static IProjectService? Projects { get; set; }
    public static IImageGenModule? ImageGen { get; set; }
    public static ICalendarModule? Calendar { get; set; }
    public static IModuleLifecycle? Lifecycle { get; set; }

    public static void Register(
        ILLMModule?            llm            = null,
        IVoiceModule?          voice          = null,
        IVoiceSynthesisModule? voiceSynthesis = null,
        IBrainModule?          brain          = null,
        IListenerModule?       listener       = null,
        IWebPushModule?        webPush        = null,
        IProjectService?       projects       = null,
        IImageGenModule?       imageGen       = null,
        ICalendarModule?       calendar       = null,
        IModuleLifecycle?      lifecycle      = null)
    {
        if (llm is not null)
            Llm = llm;
        if (voice is not null)
            Voice = voice;
        if (voiceSynthesis is not null)
            VoiceSynthesis = voiceSynthesis;
        if (brain is not null)
            Brain = brain;
        if (listener is not null)
            Listener = listener;
        if (webPush is not null)
            WebPush = webPush;
        if (projects is not null)
            Projects = projects;
        if (imageGen is not null)
            ImageGen = imageGen;
        if (calendar is not null)
            Calendar = calendar;
        if (lifecycle is not null)
            Lifecycle = lifecycle;
    }
}
