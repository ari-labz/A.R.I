namespace ARI.Listener;

public class ListenerConfig
{
    public bool Enabled { get; init; }
    public int WhisperPort { get; init; } = 8123;
    // Ideally a venv with faster-whisper; the untouched default makes ARI provision its own.
    public string PythonPath  { get; set; } = "python3";
    // A relative path is resolved against the executable folder.
    public string ScriptPath  { get; set; } = "";
    // Smaller models answer faster (base.en, small, distil-small.en).
    public string Model       { get; init; } = "base.en";
    // CTranslate2 runs on the CPU only, so this is the main speed knob.
    public int CpuThreads { get; init; } = 10;
    // Lower is snappier but splits sentences on pauses. One that sounds unfinished waits longer.
    public int SilenceMs { get; init; } = 800;
    // Recall picks lines from the likeliest notes in one step. Off, it opens notes one by one and writes them up, as for typed messages.
    public bool QuickRecall { get; init; } = true;
}
