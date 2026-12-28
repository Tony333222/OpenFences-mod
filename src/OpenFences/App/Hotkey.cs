using OpenFences.Interop;

namespace OpenFences.App;

/// <summary>
/// A global hotkey as the display string that is stored in the layout and shown in menus
/// ("Ctrl+Alt+F"), and as the (modifiers, virtual-key) pair <see cref="Native.RegisterHotKey"/> wants.
/// Only keys with an unambiguous name are offered for capture, so Format and TryParse round-trip.
/// </summary>
internal static class Hotkey
{
    // Modifier order in the display string; TryParse accepts them in any order.
    private static readonly (string Name, uint Flag)[] s_modifiers =
    [
        ("Ctrl", Native.MOD_CONTROL),
        ("Alt", Native.MOD_ALT),
        ("Win", Native.MOD_WIN),
        ("Shift", Native.MOD_SHIFT),
    ];

    /// <summary>True for the modifier keys themselves, which are never the main key of a hotkey.</summary>
    public static bool IsModifier(int vk) =>
        vk is Native.VK_CONTROL or Native.VK_MENU or Native.VK_SHIFT or Native.VK_LWIN or Native.VK_RWIN;

    /// <summary>The modifiers physically held right now, for the capture dialog.</summary>
    public static uint HeldModifiers()
    {
        uint mods = 0;
        if ((Native.GetAsyncKeyState(Native.VK_CONTROL) & 0x8000) != 0) mods |= Native.MOD_CONTROL;
        if ((Native.GetAsyncKeyState(Native.VK_MENU) & 0x8000) != 0) mods |= Native.MOD_ALT;
        if ((Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0) mods |= Native.MOD_SHIFT;
        if ((Native.GetAsyncKeyState(Native.VK_LWIN) & 0x8000) != 0 || (Native.GetAsyncKeyState(Native.VK_RWIN) & 0x8000) != 0)
            mods |= Native.MOD_WIN;
        return mods;
    }

    /// <summary>The display name of a capturable main key, or null when this key can't be used in a hotkey.</summary>
    public static string? MainKeyName(uint vk)
    {
        if (vk is >= (uint)'A' and <= (uint)'Z' or >= (uint)'0' and <= (uint)'9') return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x7B) return $"F{vk - 0x6F}"; // F1…F12
        if (vk == Native.VK_SPACE) return "Space";
        return null;
    }

    /// <summary>Just the modifiers, e.g. "Ctrl+Alt", for the live preview while a combination is being pressed.</summary>
    public static string FormatModifiers(uint mods)
    {
        var parts = new List<string>();
        foreach (var (name, flag) in s_modifiers)
            if ((mods & flag) != 0) parts.Add(name);
        return string.Join("+", parts);
    }

    /// <summary>"Ctrl+Alt+F" from the RegisterHotKey modifiers and virtual key.</summary>
    public static string Format(uint mods, uint vk)
    {
        string modsText = FormatModifiers(mods);
        string key = MainKeyName(vk) ?? $"0x{vk:X2}";
        return modsText.Length > 0 ? modsText + "+" + key : key;
    }

    /// <summary>Reads a stored hotkey string. False when it is empty or can't be understood.</summary>
    public static bool TryParse(string? text, out uint mods, out uint vk)
    {
        mods = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[] parts = text.Split('+');
        if (parts.Length < 2) return false; // a modifier and a main key are both required
        for (int i = 0; i < parts.Length - 1; i++)
        {
            uint? flag = parts[i].Trim().ToLowerInvariant() switch
            {
                "ctrl" or "control" => Native.MOD_CONTROL,
                "alt" => Native.MOD_ALT,
                "shift" => Native.MOD_SHIFT,
                "win" or "windows" => Native.MOD_WIN,
                _ => null,
            };
            if (flag is null) return false;
            mods |= flag.Value;
        }
        uint? key = KeyFromName(parts[^1].Trim());
        if (key is null) return false;
        vk = key.Value;
        return true;
    }

    private static uint? KeyFromName(string name)
    {
        if (name.Length == 1)
        {
            char c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        else if (name.Length is >= 2 and <= 3 && char.ToUpperInvariant(name[0]) == 'F'
                 && int.TryParse(name[1..], out int f) && f is >= 1 and <= 12)
            return (uint)(0x6F + f);
        else if (name.Equals("Space", StringComparison.OrdinalIgnoreCase)) return Native.VK_SPACE;
        return null;
    }
}