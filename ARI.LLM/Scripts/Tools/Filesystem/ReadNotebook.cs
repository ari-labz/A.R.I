using System.Text;
using System.Text.Json;

namespace ARI.LLM;

// A raw .ipynb is JSON that buries the code.
internal sealed class ReadNotebook : Read
{
    internal ReadNotebook(FileSystem fs) : base(fs) { }

    protected override ToolResult Decode(byte[] raw, string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            StringBuilder sb = new();
            int cellNumber = 0;
            foreach (JsonElement cell in doc.RootElement.GetProperty("cells").EnumerateArray())
            {
                cellNumber++;
                string kind = cell.TryGetProperty("cell_type", out JsonElement t) ? t.GetString() ?? "" : "";
                sb.AppendLine($"# ── cell {cellNumber} ({kind}) ──");
                sb.AppendLine(Source(cell));
                sb.AppendLine();
            }
            return sb.ToString().TrimEnd();
        }
        catch { return base.Decode(raw, path); }
    }

    private static string Source(JsonElement cell)
    {
        if (!cell.TryGetProperty("source", out JsonElement src))
            return "";
        if (src.ValueKind == JsonValueKind.String)
            return src.GetString() ?? "";
        if (src.ValueKind != JsonValueKind.Array)
            return "";

        StringBuilder sb = new();
        foreach (JsonElement line in src.EnumerateArray())
            sb.Append(line.GetString());
        return sb.ToString();
    }
}
