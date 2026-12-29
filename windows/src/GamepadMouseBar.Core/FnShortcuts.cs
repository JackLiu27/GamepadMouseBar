namespace GamepadMouseBar.Core;

public static class FnShortcuts
{
    public static readonly string[] Slots =
    {
        "up", "down", "left", "right"
    };

    public static string MenuLabel(string slot) => slot switch
    {
        "up" => "Fn + ↑",
        "down" => "Fn + ↓",
        "left" => "Fn + ←",
        "right" => "Fn + →",
        _ => "Fn + " + slot
    };

    public static string DisplayName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Not Set";
        try
        {
            string name = Path.GetFileNameWithoutExtension(path.Trim().Replace('\\', '/'));
            return string.IsNullOrWhiteSpace(name) ? "Not Set" : name;
        }
        catch
        {
            return "Not Set";
        }
    }

    public static Dictionary<string, string> Normalize(Dictionary<string, string>? source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (source == null) return result;
        foreach (var slot in Slots)
        {
            string? path = null;
            foreach (var pair in source)
            {
                if (string.Equals(pair.Key, slot, StringComparison.OrdinalIgnoreCase))
                {
                    path = pair.Value;
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(path)) continue;
            result[slot] = path.Trim();
        }
        return result;
    }
}
