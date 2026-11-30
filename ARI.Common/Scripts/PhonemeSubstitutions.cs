namespace ARI.Common;

// Owned by ARI and handed to the StyleTTS2 scripts by path, so it is never copied into the submodule.
public static class PhonemeSubstitutions
{
    public static string? Path
    {
        get
        {
            string file = System.IO.Path.Combine(Paths.BuildPath, "PhonemeSubstitutions.json");
            return File.Exists(file) ? file : null;
        }
    }
}
