using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using LotusOddEven.App.Config;

namespace LotusOddEven.App.Services;

public sealed class AppUpdateFile
{
    public required string RelativePath { get; init; }
    public required string FileName { get; init; }
    public required string DestDir { get; init; }
    public required string Md5 { get; init; }
}

/// <summary>Biking CDlgUpdate.CheckUpdate / download flow.</summary>
public sealed class AppUpdateService
{
    private readonly AppServerClient _client;

    public AppUpdateService(AppServerClient client) => _client = client;

    public async Task<(bool NeedUpdate, string ServerVersion, List<AppUpdateFile> Files)> CheckAsync(
        CancellationToken ct = default)
    {
        var (ok, version, files) = await _client.GetVersionAsync(ct).ConfigureAwait(false);
        if (!ok)
            return (false, "", new List<AppUpdateFile>());

        var local = AppServerClient.GetLocalVersion();
        if (IsOlder(version, local))
            return (false, version, new List<AppUpdateFile>());

        var baseDir = AppContext.BaseDirectory;
        var outdated = new List<AppUpdateFile>();
        foreach (var (relPath, md5) in files)
        {
            if (IsExcludedFromUpdate(relPath))
                continue;

            var normalized = relPath.Replace('/', Path.DirectorySeparatorChar);
            var full = Path.Combine(baseDir, normalized);
            if (FileMd5Matches(full, md5))
                continue;

            var slash = relPath.LastIndexOf('/');
            var destDir = slash >= 0 ? relPath[..slash].Replace('/', Path.DirectorySeparatorChar) : "";
            var fileName = slash >= 0 ? relPath[(slash + 1)..] : relPath;
            outdated.Add(new AppUpdateFile
            {
                RelativePath = relPath,
                FileName = fileName,
                DestDir = destDir,
                Md5 = md5,
            });
        }

        return (outdated.Count > 0, version, outdated);
    }

    public async Task DownloadAllAsync(
        string serverVersion,
        IReadOnlyList<AppUpdateFile> files,
        IProgress<(int Index, int Total, string FileName, long Bytes)>? progress,
        CancellationToken ct = default)
    {
        var baseDir = AppContext.BaseDirectory;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i];
            var url = string.IsNullOrEmpty(f.DestDir)
                ? $"{AppServerConfig.UpdateBase}{serverVersion}/{f.FileName}"
                : $"{AppServerConfig.UpdateBase}{serverVersion}/{f.RelativePath}";

            var destDir = string.IsNullOrEmpty(f.DestDir)
                ? baseDir
                : Path.Combine(baseDir, f.DestDir);
            Directory.CreateDirectory(destDir);
            var destPath = Path.Combine(destDir, f.FileName);
            var bakPath = destPath + ".bak";

            if (File.Exists(bakPath))
                File.Delete(bakPath);
            if (File.Exists(destPath))
                File.Move(destPath, bakPath);

            try
            {
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    total += read;
                    progress?.Report((i, files.Count, f.FileName, total));
                }
            }
            catch
            {
                // restore bak
                try
                {
                    if (File.Exists(destPath)) File.Delete(destPath);
                    if (File.Exists(bakPath)) File.Move(bakPath, destPath);
                }
                catch { /* ignore */ }
                throw;
            }
        }
    }

    public static void DeleteBackupFiles()
    {
        try
        {
            foreach (var bak in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.bak", SearchOption.AllDirectories))
            {
                try { File.Delete(bak); } catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    /// <summary>Numeric compare so 1.0.0.10 ranks above 1.0.0.9; falls back to string compare for non-numeric versions.</summary>
    private static bool IsOlder(string server, string local) =>
        Version.TryParse(server, out var s) && Version.TryParse(local, out var l)
            ? s < l
            : string.CompareOrdinal(server, local) < 0;

    /// <summary>User data rewritten at runtime; updating it would loop forever and overwrite user state.</summary>
    private static bool IsExcludedFromUpdate(string relPath) =>
        relPath.StartsWith("appdata/", StringComparison.OrdinalIgnoreCase)
        || relPath.StartsWith("LotusOddEven.App.exe.WebView2/", StringComparison.OrdinalIgnoreCase);

    private static bool FileMd5Matches(string path, string expectedMd5)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            using var stream = File.OpenRead(path);
            var hash = MD5.HashData(stream);
            var hex = Convert.ToHexString(hash);
            return string.Equals(hex, expectedMd5, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
