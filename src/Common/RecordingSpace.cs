using System.Runtime.InteropServices;

namespace CaptureCommon;

/// <summary>디스크가 가득 차기 전에 녹화를 정상적으로 마치기 위한 남은 공간 판단.</summary>
internal static class RecordingSpace
{
    public const long Minimum = 500L * 1024 * 1024;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);

    /// <summary>폴더에 쓸 수 있는 바이트 수. 네트워크 폴더도 되며, 알 수 없으면 null이다.</summary>
    public static long? Free(string directory) =>
        GetDiskFreeSpaceEx(directory, out var available, out _, out _) ? (long)Math.Min(available, long.MaxValue) : null;

    /// <summary>구간이 둘 이상이면 하나로 이을 때 전체 크기만큼 더 필요하다.</summary>
    public static long Required(IReadOnlyCollection<long> partSizes) => Minimum + (partSizes.Count > 1 ? partSizes.Sum() : 0);
}
