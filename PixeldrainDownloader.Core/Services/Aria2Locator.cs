using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using PixeldrainDownloader.Core.Models;

namespace PixeldrainDownloader.Core.Services;

public sealed record Aria2Binary(string Path, bool IsBundled);

public static class Aria2Locator
{
    private const string EmbeddedResourceName = "PixeldrainDownloader.Resources.aria2c.exe.gz";
    private static readonly object ExtractLock = new();

    public static Aria2Binary? Locate(string? appBaseDirectory = null)
    {
        var baseDir = appBaseDirectory ?? AppContext.BaseDirectory;
        var exeName = OperatingSystem.IsWindows() ? "aria2c.exe" : "aria2c";

        var bundledCandidates = new[]
        {
            Path.Combine(baseDir, "Helpers", exeName),
            Path.Combine(baseDir, exeName)
        };

        foreach (var bundled in bundledCandidates)
        {
            if (File.Exists(bundled))
            {
                return new Aria2Binary(bundled, IsBundled: true);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var extracted = TryExtractEmbeddedAria2();
            if (extracted is not null)
            {
                return new Aria2Binary(extracted, IsBundled: true);
            }
        }

        var candidates = new List<string>();

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = rawDir.Trim().Trim('"');
                if (!string.IsNullOrEmpty(dir))
                {
                    candidates.Add(Path.Combine(dir, exeName));
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            if (!string.IsNullOrEmpty(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", exeName));

                var wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(wingetPackages))
                {
                    try
                    {
                        foreach (var pkgDir in Directory.EnumerateDirectories(wingetPackages, "aria2.aria2*"))
                        {
                            foreach (var found in Directory.EnumerateFiles(pkgDir, exeName, SearchOption.AllDirectories))
                            {
                                candidates.Add(found);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible directories.
                    }
                }
            }

            if (!string.IsNullOrEmpty(userProfile))
            {
                candidates.Add(Path.Combine(userProfile, "scoop", "shims", exeName));
                candidates.Add(Path.Combine(userProfile, "scoop", "apps", "aria2", "current", exeName));
            }

            candidates.Add(Path.Combine(@"C:\ProgramData\chocolatey\bin", exeName));

            if (!string.IsNullOrEmpty(programFiles))
            {
                candidates.Add(Path.Combine(programFiles, "aria2", exeName));
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates)
        {
            if (seen.Add(path) && File.Exists(path))
            {
                return new Aria2Binary(path, IsBundled: false);
            }
        }

        return null;
    }

    private static string? TryExtractEmbeddedAria2()
    {
        var entryAssembly = Assembly.GetEntryAssembly();
        if (entryAssembly is null) return null;

        using var resourceStream = entryAssembly.GetManifestResourceStream(EmbeddedResourceName);
        if (resourceStream is null) return null;

        lock (ExtractLock)
        {
            try
            {
                var binDir = Path.Combine(AppSettings.AppDataDirectory, "bin");
                Directory.CreateDirectory(binDir);

                var targetPath = Path.Combine(binDir, "aria2c.exe");
                var stampPath = Path.Combine(binDir, "aria2c.sha256");

                var hash = Convert.ToHexString(SHA256.HashData(resourceStream));
                if (File.Exists(targetPath)
                    && File.Exists(stampPath)
                    && string.Equals(File.ReadAllText(stampPath).Trim(), hash, StringComparison.OrdinalIgnoreCase))
                {
                    return targetPath;
                }

                resourceStream.Position = 0;
                var tempPath = Path.Combine(binDir, $"aria2c.{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var gzip = new GZipStream(resourceStream, CompressionMode.Decompress, leaveOpen: true))
                    using (var output = File.Create(tempPath))
                    {
                        gzip.CopyTo(output);
                    }

                    File.Move(tempPath, targetPath, overwrite: true);
                    File.WriteAllText(stampPath, hash);
                    return targetPath;
                }
                catch
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { }
                    }
                    return File.Exists(targetPath) ? targetPath : null;
                }
            }
            catch
            {
                return null;
            }
        }
    }

    public static string? GetVersionString(string binaryPath)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = binaryPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.StartInfo.ArgumentList.Add("--version");

            if (!process.Start())
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            using var reader = new StringReader(output);
            var firstLine = reader.ReadLine()?.Trim();
            return string.IsNullOrEmpty(firstLine) ? null : firstLine;
        }
        catch
        {
            return null;
        }
    }
}
