using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CaptureCommon;

/// <summary>
/// 앱이 비정상 종료하면 녹화용 FFmpeg도 Windows가 함께 끝내게 묶는다.
/// 묶지 않으면 FFmpeg가 화면과 소리를 끝없이 계속 녹화하고, 잡고 있는 구간을 살릴 수도 없다.
/// </summary>
internal static class ChildProcesses
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateJobObjectW")]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, in ExtendedLimits limits, int length);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    // 앱이 살아 있는 동안 닫지 않는다. 앱이 끝나면 Windows가 닫으면서 묶인 프로세스를 끝낸다.
    private static readonly IntPtr job = Create();

    private static IntPtr Create()
    {
        var created = CreateJobObject(IntPtr.Zero, null);
        var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
        return created != IntPtr.Zero && SetInformationJobObject(created, ExtendedLimitInformation, limits, Marshal.SizeOf<ExtendedLimits>()) ? created : IntPtr.Zero;
    }

    /// <summary>묶지 못해도 녹화는 그대로 할 수 있으므로 예외를 내지 않고 결과만 알린다.</summary>
    public static bool EndWithApp(Process process)
    {
        try { return job != IntPtr.Zero && AssignProcessToJobObject(job, process.Handle); }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>
    /// 프로세스가 파일까지 모두 놓고 끝날 때까지 기다린다. Process.WaitForExitAsync는 강제 종료 때 종료 코드만 정해지면 돌아와서,
    /// 바로 이어 파일을 옮기거나 지우면 «사용 중»으로 실패할 수 있다.
    /// </summary>
    public static async Task WaitForExitAsync(Process process, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        await process.WaitForExitAsync().WaitAsync(timeout);
        while (!process.WaitForExit(0))
        {
            if (clock.Elapsed > timeout) throw new TimeoutException("프로세스가 끝나지 않았습니다.");
            await Task.Delay(10);
        }
    }
}
