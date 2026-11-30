namespace ARI.LLM;

internal sealed class ReadImage : Read
{
    internal ReadImage(FileSystem fs) : base(fs) { }

    protected override ToolResult Decode(byte[] raw, string path) => Image(raw, Mime(path));

    internal static ToolResult Image(byte[] bytes, string mediaType) => ToolResult.AsImage(bytes, mediaType);

    private static string Mime(string path) => Extension(path) switch
    {
        "png"           => "image/png",
        "jpg" or "jpeg" => "image/jpeg",
        "gif"           => "image/gif",
        "webp"          => "image/webp",
        "bmp"           => "image/bmp",
        _               => "application/octet-stream"
    };
}
