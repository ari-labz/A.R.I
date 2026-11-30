using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ARI.LLM;


internal static class ToolCallParser
{
    internal static string StripThinkLeaks(string argsJson)
    {
        argsJson = Regex.Replace(argsJson, @"<think>.*?</think>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);

        // Everything from an orphaned </think> onward is garbage.
        int closeIdx = argsJson.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (closeIdx >= 0)
            argsJson = argsJson[..closeIdx];

        // An orphaned open tag means the model entered think mode mid-argument.
        int openIdx = argsJson.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (openIdx >= 0)
            argsJson = argsJson[..openIdx];

        return argsJson.TrimEnd();
    }

    // Quantized models leave bare quotes inside string values.
    internal static string RepairArgs(string argsJson)
    {
        StringBuilder sb     = new(argsJson.Length);
        bool          inStr  = false;
        bool          escape = false;

        for (int i = 0; i < argsJson.Length; i++)
        {
            char c = argsJson[i];

            if (escape)
            {
                sb.Append(c);
                escape = false;
                continue;
            }

            if (c == '\\')
            {
                sb.Append(c);
                escape = true;
                continue;
            }

            if (c == '"')
            {
                if (!inStr)
                {
                    inStr = true;
                    sb.Append(c);
                    continue;
                }

                // A quote followed by : , } or ] legitimately closes the string.
                int j = i + 1;
                while (j < argsJson.Length && argsJson[j] == ' ')
                    j++;
                char next = j < argsJson.Length ? argsJson[j] : '\0';

                if (next is ':' or ',' or '}' or ']' or '\0')
                {
                    inStr = false;
                    sb.Append(c);
                }
                else
                {
                    sb.Append("\\\"");
                }
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    internal static string SalvageNativeArgs(string raw)
    {
        int cut = raw.Length;
        foreach (string m in new[] { "<tool_call", "</tool_call", "<function", "</function", "<parameter", "</parameter" })
        {
            int i = raw.IndexOf(m, StringComparison.OrdinalIgnoreCase);
            if (i >= 0 && i < cut)
                cut = i;
        }
        string s = raw[..cut];

        List<string> fields = new();
        // Preserves the model's existing JSON escaping.
        foreach (Match m in Regex.Matches(s, "\"(\\w+)\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)", RegexOptions.Singleline))
        {
            string val = m.Groups[2].Value
                .Replace("\r", "").Replace("\n", " ").Replace("\t", " ");
            val = Regex.Replace(val, @"(?:\\[nrt]|\s)+$", "");
            fields.Add($"\"{m.Groups[1].Value}\":\"{val}\"");
        }
        foreach (Match m in Regex.Matches(s, "\"(\\w+)\"\\s*:\\s*(-?\\d+)"))
            fields.Add($"\"{m.Groups[1].Value}\":{m.Groups[2].Value}");

        return fields.Count == 0 ? "{}" : "{" + string.Join(",", fields) + "}";
    }

    // So big payloads don't fill the history.
    internal static string TrimArgs(string toolName, string argsJson)
    {
        if (toolName is not ("write_file" or "edit_file"))
            return argsJson;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            JsonElement root = doc.RootElement;
            // Kept fields are emitted as their raw JSON text, so nothing is re-escaped.
            StringBuilder sb = new();
            sb.Append('{');
            bool first = true;
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (!first)
                    sb.Append(',');
                first = false;
                sb.Append(JsonSerializer.Serialize(prop.Name));
                sb.Append(':');
                // The model must be able to see what it wrote.
                sb.Append(prop.Value.GetRawText());
            }
            sb.Append('}');
            return sb.ToString();
        }
        catch { return argsJson; }
    }

    internal static bool IsTextToolCall(string accumulated, IEnumerable<string> toolNames)
    {
        string t = accumulated.TrimStart();
        if (t.Length == 0)
            return false;
        if (t.StartsWith("<tool_call", StringComparison.Ordinal) || t.StartsWith("<function=", StringComparison.Ordinal))
            return true;
        foreach (string name in toolNames)
        {
            if (!t.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (t.Length == name.Length)
                return true;
            char next = t[name.Length];
            if (next == '\n' || next == '\r' || next == '{' || next == ' ' || next == '\t')
                return true;
        }
        return false;
    }

    internal static bool IsError(string result) =>
        result.StartsWith("[Error:", StringComparison.OrdinalIgnoreCase) ||
        result.StartsWith("Error:", StringComparison.OrdinalIgnoreCase);

    internal static string EscapeLabel(string s) =>
        s.Replace("--", "&#45;&#45;").Replace(">", "&gt;");

    internal static string? TryExtractJsonString(string partialJson, string key)
    {
        string needle = "\"" + key + "\"";
        int k = partialJson.IndexOf(needle, StringComparison.Ordinal);
        if (k < 0)
            return null;

        int i = k + needle.Length;
        while (i < partialJson.Length && (char.IsWhiteSpace(partialJson[i]) || partialJson[i] == ':'))
            i++;
        // Value not a string, or not started
        if (i >= partialJson.Length || partialJson[i] != '"')
            return null;
        // Past the opening quote.
        i++;

        StringBuilder sb = new();
        while (i < partialJson.Length)
        {
            char c = partialJson[i];
            if (c == '\\')
            {
                // Escape sequence not yet complete.
                if (i + 1 >= partialJson.Length)
                    return null;
                char n = partialJson[i + 1];
                if (n == 'u')
                {
                    // \uXXXX not fully streamed yet.
                    if (i + 6 > partialJson.Length)
                        return null;
                    if (int.TryParse(partialJson.AsSpan(i + 2, 4), System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out int code))
                        sb.Append((char)code);
                    i += 6;
                    continue;
                }
                sb.Append(n switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f', _ => n });
                i += 2;
                continue;
            }
            // Closing quote reached — value complete
            if (c == '"')
                return sb.ToString();
            sb.Append(c);
            i++;
        }
        // Closing quote not yet streamed.
        return null;
    }
}
