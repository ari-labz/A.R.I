namespace ARI.LLM;

public class LLMConfig
{
    public bool Enabled { get; init; }
    // Empty means the standard models folder (~/ARI/Models, or MODELS_PATH), which survives updates. A relative path here
    // is taken from the install folder, so a config missing this key must not default to one.
    public string                  ModelsPath { get; init; } = "";
    public List<LlamaServerConfig> Servers { get; init; } = new();
}

public class LlamaServerConfig
{
    public string Name          { get; init; } = "";
    public string Endpoint      { get; init; } = "";
    public int Port { get; init; } = 8081;
    public int ContextSize { get; init; } = 32768;
    public int ParallelSlots { get; init; } = 1;
    public bool AutoStart { get; init; } = true;
}
