using System.IO;

namespace CaptureCommon;

internal static class FfmpegLocator
{
    /// <summary>앱 폴더, 사용자가 고른 파일, PATH 순서로 있는 것만 돌려준다. 현재 작업 폴더는 보지 않는다.</summary>
    public static IEnumerable<string> Candidates(string? chosen = null)
    {
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) yield return local;

        if (chosen is not null && Path.IsPathFullyQualified(chosen) && File.Exists(chosen)) yield return chosen;

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidateDirectory = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(candidateDirectory)) continue;
            var candidate = Path.Combine(candidateDirectory, "ffmpeg.exe");
            if (File.Exists(candidate)) yield return candidate;
        }
    }

    public static string? Find(string? chosen = null) => Candidates(chosen).FirstOrDefault();
}
