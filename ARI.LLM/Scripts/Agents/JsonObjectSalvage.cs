namespace ARI.LLM;

// A cut-off array still yields every object that closed.
internal static class JsonObjectSalvage
{
    internal static List<string> CompleteObjects(string content)
    {
        List<string> objects = new();
        int arrayStart = content.IndexOf('[');
        if (arrayStart < 0)
            return objects;

        // Brace depth inside the array.
        int  depth     = 0;
        int  objStart  = -1;
        bool inString  = false;
        bool escaped   = false;
        for (int i = arrayStart + 1; i < content.Length; i++)
        {
            char c = content[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                    inString = false;
                continue;
            }
            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    if (depth == 0)
                        objStart = i;
                    depth++;
                    break;
                case '}':
                    if (depth > 0 && --depth == 0 && objStart >= 0)
                    {
                        objects.Add(content[objStart..(i + 1)]);
                        objStart = -1;
                    }
                    break;
                case ']':
                    // The array closed properly.
                    if (depth == 0)
                        return objects;
                    break;
            }
        }
        return objects;
    }
}
