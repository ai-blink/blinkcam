using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace CaptureCommon;

internal enum FfmpegProblem { None, NotFound, WrongName, CannotRun }

/// <summary>
/// 사용자가 따로 받은 FFmpeg 하나. 실행되는지와 BlinkCam이 쓰는 기능이 있는지 확인하고, 문제가 있으면 할 일을 쉬운 말로 알려 준다.
/// </summary>
internal sealed record FfmpegTool(string? Path, FfmpegProblem Problem, IReadOnlySet<string> Features)
{
    public const string DownloadPage = "https://ffmpeg.org/download.html";

    // BlinkCam이 실제로 쓰는 기능과, 없으면 할 수 없는 일.
    private static readonly Dictionary<string, string> uses = new(StringComparer.Ordinal)
    {
        ["gdigrab"] = "화면 녹화·캡처", ["dshow"] = "마이크·카메라",
        ["libx264"] = "MP4·MKV 녹화", ["gif"] = "GIF 녹화", ["mpeg4"] = "AVI 녹화", ["png"] = "화면 캡처",
        ["aac"] = "영상 소리·M4A 녹음", ["libmp3lame"] = "MP3 녹음", ["pcm_s16le"] = "WAV 녹음",
        ["pad"] = "화면 녹화", ["scale"] = "화면 녹화", ["overlay"] = "카메라·그림 합성", ["setpts"] = "화면 녹화",
        ["volume"] = "소리 녹음", ["amix"] = "소리 녹음", ["alimiter"] = "소리 녹음", ["aresample"] = "소리 녹음", ["asetpts"] = "소리 녹음",
        ["-stats_period"] = "녹화", ["-fps_mode"] = "소리와 화면 맞추기", ["-enc_time_base"] = "소리와 화면 맞추기", ["-shortest_buf_duration"] = "소리와 화면 맞추기"
    };

    private static readonly ConcurrentDictionary<(string Path, long Size, DateTime Written), FfmpegTool> inspected = new();
    private static readonly IReadOnlySet<string> none = new HashSet<string>();

    /// <summary>쓸 FFmpeg를 고른다. 순서대로 보되, 빠진 기능이 있으면 기능이 더 많은 다음 후보를 쓴다. 그래야 새로 고른 파일이 옛 파일에 가려지지 않는다.</summary>
    public static async Task<FfmpegTool> FindAsync(string? chosen)
    {
        FfmpegTool? best = null; var fewest = int.MaxValue;
        foreach (var candidate in FfmpegLocator.Candidates(chosen))
        {
            var tool = await InspectAsync(candidate);
            var missing = tool.Problem == FfmpegProblem.None ? uses.Keys.Count(use => !tool.Features.Contains(use)) : int.MaxValue - 1;
            if (missing < fewest) { best = tool; fewest = missing; }
            if (missing == 0) break;
        }
        return best ?? new FfmpegTool(null, FfmpegProblem.NotFound, none);
    }

    public static async Task<FfmpegTool> InspectAsync(string file)
    {
        // 설치 프로그램 같은 다른 파일을 실행해 보지 않는다.
        if (!System.IO.Path.GetFileName(file).Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)) return new(file, FfmpegProblem.WrongName, none);
        var info = new FileInfo(file);
        if (!System.IO.Path.IsPathFullyQualified(file) || !info.Exists) return new(file, FfmpegProblem.NotFound, none);
        var key = (info.FullName, info.Length, info.LastWriteTimeUtc);
        if (inspected.TryGetValue(key, out var known)) return known;
        try
        {
            if (!(await ReadAsync(info.FullName, "-version")).StartsWith("ffmpeg version", StringComparison.Ordinal)) return new(info.FullName, FfmpegProblem.CannotRun, none);
            var lists = await Task.WhenAll(new[] { "-devices", "-encoders", "-filters" }.Select(list => ReadAsync(info.FullName, "-hide_banner", list)));
            var options = await ReadAsync(info.FullName, "-hide_banner", "-h", "long");
            var features = lists.SelectMany(text => Regex.Matches(text, @"^ \S+ +(\w+) ", RegexOptions.Multiline))
                .Concat(Regex.Matches(options, @"^(-\w+)", RegexOptions.Multiline)).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            return inspected[key] = new FfmpegTool(info.FullName, FfmpegProblem.None, features);
        }
        // 잠깐 느려서 실패했을 수도 있으므로 실패는 기억하지 않는다.
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or TimeoutException or InvalidOperationException) { return new(info.FullName, FfmpegProblem.CannotRun, none); }
    }

    /// <summary>이 명령에 필요한데 이 FFmpeg에 없는 기능.</summary>
    public string[] Missing(IEnumerable<string> arguments) => Needs(arguments).Where(use => !Features.Contains(use)).ToArray();

    /// <summary>지금 하려는 일을 할 수 없으면 이유와 할 일. 할 수 있으면 null이다.</summary>
    public string? Guide(IEnumerable<string> arguments, string? chosen = null) => Problem switch
    {
        FfmpegProblem.NotFound when chosen is not null => "전에 고른 ffmpeg.exe가 그 자리에 없습니다. 파일을 다시 골라 주세요.",
        FfmpegProblem.NotFound => "녹화하려면 무료 프로그램 FFmpeg가 필요합니다. 내려받아 압축을 푼 뒤 ffmpeg.exe를 골라 주세요.",
        FfmpegProblem.WrongName => "고른 파일은 ffmpeg.exe가 아닙니다. 압축을 푼 폴더의 bin 안에서 ffmpeg.exe를 골라 주세요.",
        FfmpegProblem.CannotRun => "이 ffmpeg.exe는 실행되지 않습니다. Windows용 FFmpeg를 다시 받아 골라 주세요.",
        _ => Missing(arguments) is { Length: > 0 } missing ? $"지금 FFmpeg로는 {Describe(missing)} 기능을 쓸 수 없습니다. 다른 FFmpeg를 받아 골라 주세요." : null
    };

    /// <summary>쓸 수는 있지만 일부 기능이 빠졌으면 그 내용. 모두 있으면 null이다.</summary>
    public string? Limits() => uses.Keys.Where(use => !Features.Contains(use)).ToArray() is { Length: > 0 } missing ? Describe(missing) : null;

    private static string Describe(string[] missing) => string.Join(", ", missing.Select(use => uses[use]).Distinct()) + $"({string.Join(", ", missing)})";

    private static IEnumerable<string> Needs(IEnumerable<string> arguments)
    {
        var needs = new HashSet<string>(StringComparer.Ordinal); string previous = "";
        foreach (var argument in arguments)
        {
            if (previous is "-c:v" or "-c:a" or "-f") needs.Add(argument);
            else if (previous is "-filter_complex" or "-vf") needs.UnionWith(Regex.Matches(argument, @"(?:^|[,;\]])(\w+)(?==)").Select(match => match.Groups[1].Value));
            else if (argument.StartsWith('-')) needs.Add(argument.Split(':')[0]);
            previous = argument;
        }
        needs.IntersectWith(uses.Keys);
        return needs;
    }

    [DllImport("kernel32.dll")] private static extern uint GetErrorMode();
    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);

    private static async Task<string> ReadAsync(string file, params string[] arguments)
    {
        SetErrorMode(GetErrorMode() | 1); // DLL이 빠진 파일을 골라도 Windows 오류 창이 뜨지 않게 한다.
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("FFmpeg를 시작할 수 없습니다.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try { await Task.WhenAll(output, errors, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException) { process.Kill(entireProcessTree: true); throw; }
        return await output;
    }
}
