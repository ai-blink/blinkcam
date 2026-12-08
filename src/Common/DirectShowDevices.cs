using System.Text.RegularExpressions;

namespace CaptureCommon;

internal sealed record DirectShowDevice(string Name, string Id, string Kind);

internal static class DirectShowDevices
{
    public static DirectShowDevice[] Parse(string output)
    {
        var devices = new List<DirectShowDevice>();
        string? name = null, kind = null;
        foreach (var line in output.Split('\n'))
        {
            var device = Regex.Match(line, "\\\"([^\\\"\\r\\n]+)\\\"\\s+\\((audio|video)\\)");
            if (device.Success)
            {
                if (name is not null) devices.Add(new(name, name, kind!));
                name = device.Groups[1].Value; kind = device.Groups[2].Value;
                continue;
            }
            var alternative = Regex.Match(line, "Alternative name\\s+\\\"([^\\\"\\r\\n]+)\\\"");
            if (name is not null && alternative.Success)
            {
                devices.Add(new(name, alternative.Groups[1].Value, kind!));
                name = null; kind = null;
            }
        }
        if (name is not null) devices.Add(new(name, name, kind!));
        return devices.DistinctBy(device => (device.Kind, device.Id)).ToArray();
    }
}
