using System.IO;

namespace CaptureCommon;

internal static class FfmpegLocator
{
    public static string? Find()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidateDirectory = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(candidateDirectory)) continue;
            var candidate = Path.Combine(candidateDirectory, "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }

        const string existingInstall = @"C:\dev\tools\ffmpeg\bin\ffmpeg.exe";
        return File.Exists(existingInstall) ? existingInstall : null;
    }
}
