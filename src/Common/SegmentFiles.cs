using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace CaptureCommon;

/// <summary>
/// 녹화 구간 파일의 길이 확인·연결·정리와, 비정상 종료로 남은 구간 찾기.
/// 완성 파일을 만든 뒤 그 재료로 쓴 구간만 지운다. 쓰지 못한 구간이 있는 폴더는 그대로 둔다.
/// </summary>
internal static class SegmentFiles
{
    public const string FolderPrefix = ".blinkcam-session-";
    private const string LockName = "session.lock", ManifestName = "segments.ffconcat";

    /// <summary>녹화 중인 폴더 표시. 앱이 죽으면 Windows가 닫으면서 지운다.</summary>
    public static FileStream Lock(string directory) =>
        new(Path.Combine(directory, LockName), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    /// <summary>재생할 수 있는 길이(마이크로초). 읽을 수 없으면 0이다. 큰 파일도 머리 정보만 읽고, 길이가 없을 때만 전체를 훑는다.</summary>
    public static async Task<long> MeasureAsync(string executable, string file)
    {
        if (!File.Exists(file) || new FileInfo(file).Length == 0) return 0;
        var header = await RunAsync(executable, TimeSpan.FromSeconds(15), "-hide_banner", "-i", file);
        var match = Regex.Match(header.Error, @"Duration: (\d+):(\d\d):(\d\d(?:\.\d+)?)");
        if (match.Success)
        {
            var seconds = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 3600d + int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 60d
                + double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            if (seconds > 0) return (long)(seconds * 1_000_000);
        }
        if (!header.Error.Contains("Duration: N/A", StringComparison.Ordinal)) return 0;
        var scan = await RunAsync(executable, TimeSpan.FromMinutes(2), "-hide_banner", "-loglevel", "error", "-progress", "pipe:1", "-i", file, "-map", "0", "-c", "copy", "-f", "null", "-");
        long duration = 0;
        foreach (var line in scan.Output.Split('\n'))
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out var value)) duration = Math.Max(duration, value);
        return duration;
    }

    /// <summary>구간을 완성 파일 하나로 만들고, 쓴 구간을 지운다. 실패하면 구간은 모두 그대로 남는다.</summary>
    public static async Task AssembleAsync(string executable, string directory, IReadOnlyList<string> parts, string output)
    {
        if (parts.Count == 1) { File.Move(parts[0], output, overwrite: false); return; }
        long expected = 0;
        foreach (var part in parts) expected += await MeasureAsync(executable, part);
        // Generated basenames only: no user path is inserted into ffconcat syntax.
        var manifest = Path.Combine(directory, ManifestName);
        var merged = Path.Combine(directory, "merged" + Path.GetExtension(output));
        try
        {
            await File.WriteAllLinesAsync(manifest, new[] { "ffconcat version 1.0" }.Concat(parts.Select(p => "file '" + Path.GetFileName(p) + "'")));
            var result = await RunAsync(executable, TimeSpan.FromMinutes(2), "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "1", "-i", manifest, "-map", "0", "-c", "copy", "-y", merged);
            if (result.ExitCode != 0) throw new IOException("녹화 구간 연결 실패: " + result.Error);
            // 구간을 지우기 전에 이은 파일이 짧아지지 않았는지 확인한다.
            var actual = await MeasureAsync(executable, merged);
            if (actual < expected - Math.Max(1_000_000, expected / 50)) throw new IOException("이은 녹화의 길이가 구간보다 짧습니다.");
            File.Move(merged, output, overwrite: false);
        }
        catch { TryDelete(merged); TryDelete(manifest); throw; }
        TryDelete(manifest);
        foreach (var part in parts) TryDelete(part);
    }

    /// <summary>비어 있을 때만 지운다. 구간이 하나라도 남아 있으면 Windows가 거부한다.</summary>
    public static void DeleteIfEmpty(string directory)
    {
        try { Directory.Delete(directory, recursive: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>저장 폴더에서 지금 녹화 중이 아니면서 재생할 수 있는 구간이 남은 폴더를 찾는다. 아무것도 바꾸지 않는다.</summary>
    public static async Task<string[]> FindRecoverableAsync(string executable, string recordingFolder)
    {
        var found = new List<string>();
        if (!Directory.Exists(recordingFolder)) return Array.Empty<string>();
        foreach (var directory in Directory.EnumerateDirectories(recordingFolder, FolderPrefix + "*").Order(StringComparer.Ordinal))
        {
            var parts = Parts(directory);
            if (parts.Length == 0 || InUse(directory, parts)) continue;
            foreach (var part in parts)
                if (await MeasureAsync(executable, part) > 0) { found.Add(directory); break; }
        }
        return found.ToArray();
    }

    /// <summary>남은 구간을 완성 파일로 만든다. 읽지 못한 구간은 폴더에 남긴다.</summary>
    public static async Task RecoverAsync(string executable, string directory, Func<string, string> outputFor)
    {
        using (Lock(directory))
        {
            var usable = await UsableAsync(executable, Parts(directory));
            if (usable.Count == 0) throw new IOException("재생할 수 있는 구간이 없습니다: " + directory);
            await AssembleAsync(executable, directory, usable, outputFor(Path.GetExtension(usable[0])));
        }
        DeleteIfEmpty(directory);
    }

    public static async Task<List<string>> UsableAsync(string executable, IEnumerable<string> parts)
    {
        var usable = new List<string>();
        foreach (var part in parts) if (await MeasureAsync(executable, part) > 0) usable.Add(part);
        return usable;
    }

    private static string[] Parts(string directory)
    {
        try { return Directory.GetFiles(directory, "part-*").Where(file => new FileInfo(file).Length > 0).Order(StringComparer.Ordinal).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    private static bool InUse(string directory, string[] parts)
    {
        // 잠금부터 본다. 녹화 중이거나 일시정지한 폴더의 구간은 잠깐이라도 열지 않는다.
        foreach (var file in parts.Prepend(Path.Combine(directory, LockName)))
        {
            if (!File.Exists(file)) continue;
            try { using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(string executable, TimeSpan timeout, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("FFmpeg를 시작할 수 없습니다.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(timeout); }
        catch (TimeoutException) { process.Kill(entireProcessTree: true); await ChildProcesses.WaitForExitAsync(process, TimeSpan.FromSeconds(5)); throw; }
        return (process.ExitCode, await output, await error);
    }
}
