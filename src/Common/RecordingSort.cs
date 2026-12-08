using System.IO;

namespace CaptureCommon;

internal static class RecordingSort
{
    public static bool MatchesType(string extension, int filter)
    {
        return filter switch
        {
            1 => extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase) || extension.Equals(".avi", StringComparison.OrdinalIgnoreCase) || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase),
            2 => extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) || extension.Equals(".wav", StringComparison.OrdinalIgnoreCase),
            3 => extension.Equals(".png", StringComparison.OrdinalIgnoreCase) || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    public static FileInfo[] Apply(IEnumerable<FileInfo> files, int order)
    {
        var sorted = order switch
        {
            1 => files.OrderBy(file => file.CreationTime),
            2 => files.OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase),
            3 => files.OrderByDescending(file => file.Name, StringComparer.CurrentCultureIgnoreCase),
            4 => files.OrderBy(file => file.Length),
            5 => files.OrderByDescending(file => file.Length),
            _ => files.OrderByDescending(file => file.CreationTime)
        };
        return sorted.ThenBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
