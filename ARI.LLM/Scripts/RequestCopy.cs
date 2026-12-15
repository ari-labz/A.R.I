using System.Text.RegularExpressions;

namespace ARI.LLM;

// The copies of a request kept for inspection (the DTI page and its log) hold pictures as text. A chat with many pictures
// sends all of them again with every step, so one chat grew to hundreds of megabytes and the DTI page never finished loading.
internal static partial class RequestCopy
{
    [GeneratedRegex(@"data:([\w.+-]+/[\w.+-]+);base64,[A-Za-z0-9+/=]+")]
    private static partial Regex Picture();

    internal static string WithoutPictures(string json) =>
        json.Contains(";base64,", StringComparison.Ordinal)
            ? Picture().Replace(json, m => $"[{m.Groups[1].Value}, {m.Length * 3 / 4 / 1024:N0} KB, not kept]")
            : json;
}
