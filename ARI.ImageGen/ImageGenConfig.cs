namespace ARI.ImageGen;

public class ImageGenConfig
{
    // Settable so the control panel can change the model and drawing defaults live; the server settings still wait for a restart.
    public bool   Enabled     { get; set; }
    public string ComfyUiPath { get; set; } = "";
    public int    Port        { get; set; } = 8188;
    public int    IdleSeconds { get; set; } = 600;

    // Empty means ARI installs and runs its own ComfyUI.
    public string RemoteUrl { get; set; } = "";

    // Set by the user in AriConfig.json, never hardcoded in the repo.
    public string Checkpoint { get; set; } = "";

    public string Sampler   { get; set; } = "euler";
    public string Scheduler { get; set; } = "normal";
    public double Cfg       { get; set; } = 7.0;
    public int    Steps     { get; set; } = 25;
    public int    Width     { get; set; } = 1024;
    public int    Height    { get; set; } = 1024;

    public bool IsRemote => !string.IsNullOrWhiteSpace(RemoteUrl);
}
