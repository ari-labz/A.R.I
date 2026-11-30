using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.Core;

// Only fills gaps: a file that already exists is the user's and is never overwritten.
public static class AppDataSeeder
{
    public static void Seed(string defaultsDir, string appDataDir)
    {
        if (!Directory.Exists(defaultsDir))
        {
            Shared.Logger.LogWarning("[AppDataSeeder] Defaults directory not found at {Path} — skipping seed.", defaultsDir);
            return;
        }

        Shared.Logger.LogInformation("[AppDataSeeder] Seeding app data...");

        int seeded = 0;
        foreach (string sourcePath in Directory.EnumerateFiles(defaultsDir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(defaultsDir, sourcePath);
            string destinationPath = Path.Combine(appDataDir, relative);

            if (File.Exists(destinationPath))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath);
            Shared.Logger.LogInformation("[AppDataSeeder] Seeded {File}", relative);
            seeded++;
        }

        Shared.Logger.LogInformation("[AppDataSeeder] Seeding complete ({Count} file(s) added).", seeded);
    }
}
