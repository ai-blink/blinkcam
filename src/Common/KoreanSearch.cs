using System.Text;

namespace CaptureCommon;

internal static class KoreanSearch
{
    private const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";

    public static bool Matches(string name, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        if (name.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return true;
        var initials = new StringBuilder(name.Length);
        foreach (var ch in name)
            initials.Append(ch is >= '가' and <= '힣' ? Initials[(ch - '가') / 588] : char.ToLower(ch));
        return initials.ToString().Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }
}
