using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DesktopAmbient;

[Flags]
internal enum HotkeyModifiers : uint { Alt = 1, Control = 2, Shift = 4, Windows = 8 }

internal readonly record struct LightingShortcut(bool Enabled, HotkeyModifiers Modifiers, uint Key)
{
    internal static LightingShortcut Default => new(false, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'L');
    internal bool IsValid => (Modifiers & ~(HotkeyModifiers)15) == 0 &&
        (Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Control | HotkeyModifiers.Windows)) != 0 &&
        (Key is >= 'A' and <= 'Z' or >= '0' and <= '9' or >= 0x70 and <= 0x7A);
}

// This lives in HKCU, not layout.json or a named profile. The entire choice is one registry value.
internal static class LightingShortcutSettings
{
    private const string Path = @"Software\Donovan\DesktopAmbient";
    private const string Value = "LightsHotkeyV1";

    internal static LightingShortcut Load()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Path);
        return Decode(key?.GetValue(Value) as string);
    }

    internal static LightingShortcut Decode(string? text)
    {
        if (text?.Split(':') is not [var enabled, var mod, var vk] || enabled is not ("0" or "1") ||
            !uint.TryParse(mod, out var modifiers) || !uint.TryParse(vk, out var key)) return LightingShortcut.Default;
        var result = new LightingShortcut(enabled == "1", (HotkeyModifiers)modifiers, key);
        return result.IsValid ? result : LightingShortcut.Default;
    }

    internal static string Encode(LightingShortcut shortcut) => $"{(shortcut.Enabled ? 1 : 0)}:{(uint)shortcut.Modifiers}:{shortcut.Key}";

    // An existing registration warning is informational until the user edits this setting.
    internal static string? SaveChange(LightingShortcut current, LightingShortcut requested, Func<LightingShortcut, string?> apply) =>
        requested == current ? null : apply(requested);

    internal static void Save(LightingShortcut shortcut)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Path);
        key.SetValue(Value, Encode(shortcut), RegistryValueKind.String);
    }
}

internal sealed class LightingHotkey
{
    internal const int MessageId = 0x0312; // WM_HOTKEY
    private const uint NoRepeat = 0x4000;
    private int id, nextId = 0x4900;
    private nint hwnd;
    private LightingShortcut registered;

    internal void Apply(nint window, LightingShortcut shortcut, Action? persist = null)
    {
        if (!shortcut.IsValid) throw new ArgumentException("Choose a key with Ctrl, Alt, or Win.");
        if (id != 0 && hwnd == window && registered == shortcut)
        {
            persist?.Invoke();
            return;
        }
        if (!shortcut.Enabled)
        {
            persist?.Invoke();
            Release();
            return;
        }
        // Acquire the replacement before giving up a working binding. Old queued WM_HOTKEYs keep their old ID.
        var candidate = nextId++;
        if (nextId >= 0xBFFF) nextId = 0x4900;
        if (!RegisterHotKey(window, candidate, (uint)shortcut.Modifiers | NoRepeat, shortcut.Key))
        {
            var code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, code == 1409 ? "That shortcut is already in use. Choose another shortcut." :
                $"Windows could not register that shortcut ({new Win32Exception(code).Message}).");
        }
        try { persist?.Invoke(); }
        catch { _ = UnregisterHotKey(window, candidate); throw; }
        Release();
        hwnd = window;
        id = candidate;
        registered = shortcut;
    }

    internal bool Matches(nint window, nint messageId, nint keyData)
    {
        var bits = unchecked((uint)keyData);
        return id != 0 && hwnd == window && messageId == id && (bits >> 16) == registered.Key &&
            (bits & 0xF) == (uint)registered.Modifiers;
    }

    internal void Release()
    {
        if (id == 0) return;
        _ = UnregisterHotKey(hwnd, id);
        id = 0;
        hwnd = 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
