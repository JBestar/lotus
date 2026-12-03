using System.IO;

namespace LotusOddEven.App.Services;

/// <summary>
/// App files live in the project folder (or beside the exe when published)
/// so an OS reinstall does not drop account, profiles, card map, or calibration.
/// </summary>
public static class AppStorage
{
    public static string? ProjectRoot { get; } = FindProjectRoot();

    public static string DirectoryPath { get; } = ResolveDirectory();

    public static string LogsDirectory =>
        Path.Combine(ProjectRoot ?? AppContext.BaseDirectory, "logs");

    private static string ResolveDirectory()
    {
        var root = ProjectRoot ?? AppContext.BaseDirectory;
        var dir = Path.Combine(root, "appdata");
        Directory.CreateDirectory(dir);
        TryMigrateLegacy(dir);
        return dir;
    }

    private static void TryMigrateLegacy(string dest)
    {
        var legacyDirs = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LotusOddEven"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LotusOddEven")
        };

        foreach (var srcDir in legacyDirs)
        {
            if (!Directory.Exists(srcDir))
                continue;

            foreach (var src in Directory.EnumerateFiles(srcDir))
            {
                var name = Path.GetFileName(src);
                if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                    continue;

                var destFile = Path.Combine(dest, name);
                if (File.Exists(destFile))
                    continue;

                try
                {
                    File.Copy(src, destFile);
                }
                catch
                {
                    // Keep the legacy copy if the project folder is locked.
                }
            }
        }
    }

    private static string? FindProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var hasSrc = Directory.Exists(Path.Combine(dir.FullName, "src"));
            var hasSlnx = File.Exists(Path.Combine(dir.FullName, "LotusOddEven.slnx"));
            var hasSln = File.Exists(Path.Combine(dir.FullName, "LotusOddEven.sln"));
            if (hasSrc || hasSlnx || hasSln)
                return dir.FullName;
        }

        return null;
    }
}
