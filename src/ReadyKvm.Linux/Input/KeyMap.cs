namespace ReadyKvm.Linux.Input;

/// <summary>
/// Turns the keys other PCs send (Windows virtual-key + PC scan code) into Linux key codes. The scan code names
/// the physical key, so the Linux PC applies its own keyboard layout, exactly as with a keyboard plugged into it.
/// </summary>
internal static class KeyMap
{
    private const ushort VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkPause = 0x13, VkSnapshot = 0x2C, VkNumLock = 0x90;

    // Scan codes 0x01-0x53 and 0x57-0x58 have the same number as their Linux key code.
    private static readonly Dictionary<ushort, ushort> Base = new()
    {
        [0x56] = 86,  // KEY_102ND (the extra key left of Z on ISO keyboards)
        [0x59] = 117, // KEY_KPEQUAL
        [0x64] = 183, [0x65] = 184, [0x66] = 185, [0x67] = 186, [0x68] = 187, [0x69] = 188, // F13-F18
        [0x6A] = 189, [0x6B] = 190, [0x6C] = 191, [0x6D] = 192, [0x6E] = 193, [0x76] = 194, // F19-F24
        [0x70] = 93,  // KEY_KATAKANAHIRAGANA
        [0x71] = 123, // KEY_HANJA
        [0x72] = 122, // KEY_HANGEUL
        [0x73] = 89,  // KEY_RO
        [0x79] = 92,  // KEY_HENKAN
        [0x7B] = 94,  // KEY_MUHENKAN
        [0x7D] = 124, // KEY_YEN
        [0x7E] = 121, // KEY_KPCOMMA
    };

    // Keys with the E0 prefix (extended).
    private static readonly Dictionary<ushort, ushort> Extended = new()
    {
        [0x10] = 165, // KEY_PREVIOUSSONG
        [0x19] = 163, // KEY_NEXTSONG
        [0x1C] = 96,  // KEY_KPENTER
        [0x1D] = 97,  // KEY_RIGHTCTRL
        [0x20] = 113, // KEY_MUTE
        [0x21] = 140, // KEY_CALC
        [0x22] = 164, // KEY_PLAYPAUSE
        [0x24] = 166, // KEY_STOPCD
        [0x2E] = 114, // KEY_VOLUMEDOWN
        [0x30] = 115, // KEY_VOLUMEUP
        [0x32] = 172, // KEY_HOMEPAGE
        [0x35] = 98,  // KEY_KPSLASH
        [0x37] = 99,  // KEY_SYSRQ (Print Screen)
        [0x38] = 100, // KEY_RIGHTALT (AltGr)
        [0x46] = 119, // KEY_PAUSE (Ctrl+Break)
        [0x47] = 102, // KEY_HOME
        [0x48] = 103, // KEY_UP
        [0x49] = 104, // KEY_PAGEUP
        [0x4B] = 105, // KEY_LEFT
        [0x4D] = 106, // KEY_RIGHT
        [0x4F] = 107, // KEY_END
        [0x50] = 108, // KEY_DOWN
        [0x51] = 109, // KEY_PAGEDOWN
        [0x52] = 110, // KEY_INSERT
        [0x53] = 111, // KEY_DELETE
        [0x5B] = 125, // KEY_LEFTMETA (Windows key)
        [0x5C] = 126, // KEY_RIGHTMETA
        [0x5D] = 127, // KEY_COMPOSE (Menu key)
        [0x5E] = 116, // KEY_POWER
        [0x5F] = 142, // KEY_SLEEP
        [0x63] = 143, // KEY_WAKEUP
        [0x65] = 217, // KEY_SEARCH
        [0x66] = 156, // KEY_BOOKMARKS
        [0x67] = 173, // KEY_REFRESH
        [0x68] = 128, // KEY_STOP
        [0x69] = 159, // KEY_FORWARD
        [0x6A] = 158, // KEY_BACK
        [0x6B] = 157, // KEY_COMPUTER
        [0x6C] = 155, // KEY_MAIL
        [0x6D] = 226, // KEY_MEDIA
    };

    // Only used when a key arrives without a scan code (some apps on Windows inject keys that way).
    private static readonly Dictionary<ushort, (ushort Scan, bool Extended)> FromVirtualKey = BuildVirtualKeyTable();

    // The other way: a key pressed on this PC, as Windows' keyboard hook would report it.
    private static readonly Dictionary<ushort, (ushort Vk, ushort Scan, bool Extended)> ToWindows = BuildReverseTable();

    /// <summary>
    /// A key pressed on this PC as a Windows virtual key, scan code and extended flag, or null for a key Windows
    /// has no code for. <paramref name="keysym"/> is what the key types in the keyboard layout in use, if known:
    /// letters are named after it (so Z on a German keyboard is sent as Z), everything else after the key's place.
    /// </summary>
    public static (ushort Vk, ushort Scan, bool Extended)? FromLinux(ushort code, uint? keysym = null)
    {
        if (!ToWindows.TryGetValue(code, out var key))
        {
            return null;
        }

        // XKB keysyms for the Latin letters are their ASCII codes (lower and upper case).
        if (keysym is >= 'a' and <= 'z')
        {
            return key with { Vk = (ushort)(keysym.Value - 'a' + 'A') };
        }

        if (keysym is >= 'A' and <= 'Z')
        {
            return key with { Vk = (ushort)keysym.Value };
        }

        return key;
    }

    /// <summary>True for Shift, Ctrl, Alt, the Windows keys and the lock keys (they don't repeat when held).</summary>
    public static bool IsModifier(ushort code) => code is 29 or 42 or 54 or 56 or 58 or 69 or 70 or 97 or 100 or 125 or 126;

    /// <summary>The Linux key code for a key, or 0 if there is none.</summary>
    public static ushort ToLinux(ushort vk, ushort scan, bool extended)
    {
        // Windows reports these two with each other's scan-code flags; the virtual key is unambiguous.
        if (vk == VkPause)
        {
            return 119; // KEY_PAUSE
        }

        if (vk == VkNumLock)
        {
            return 69; // KEY_NUMLOCK
        }

        if (vk == VkSnapshot)
        {
            return 99; // KEY_SYSRQ
        }

        if (scan == 0 && FromVirtualKey.TryGetValue(vk, out var fromVk))
        {
            (scan, extended) = fromVk;
        }

        if (scan == 0)
        {
            return 0;
        }

        if (extended)
        {
            // E0 2A / E0 36 are "fake shift" codes some keyboards send around other keys: not real keys.
            return Extended.TryGetValue(scan, out var e) ? e : (ushort)0;
        }

        if (scan is >= 0x01 and <= 0x53 or 0x57 or 0x58)
        {
            return scan;
        }

        return Base.TryGetValue(scan, out var b) ? b : (ushort)0;
    }

    /// <summary>Every key code <see cref="ToLinux"/> can return (the virtual keyboard declares these).</summary>
    public static IEnumerable<ushort> AllKeys()
    {
        var keys = new SortedSet<ushort>();
        for (ushort code = 0x01; code <= 0x53; code++)
        {
            keys.Add(code);
        }

        keys.Add(0x57);
        keys.Add(0x58);
        keys.UnionWith(Base.Values);
        keys.UnionWith(Extended.Values);
        keys.Add(119);
        return keys;
    }

    private static Dictionary<ushort, (ushort Vk, ushort Scan, bool Extended)> BuildReverseTable()
    {
        // Virtual keys by scan code, as the keyboard hook names them: left and right modifiers apart, and the
        // number pad as digits (Num Lock on).
        var vkByScan = new Dictionary<(ushort, bool), ushort>();
        foreach (var (vk, place) in FromVirtualKey.OrderBy(p => p.Key))
        {
            vkByScan.TryAdd(place, vk);
        }

        vkByScan[(0x2A, false)] = 0xA0; // left Shift
        vkByScan[(0x36, false)] = 0xA1; // right Shift
        vkByScan[(0x1D, false)] = 0xA2; // left Ctrl
        vkByScan[(0x1D, true)] = 0xA3;  // right Ctrl
        vkByScan[(0x38, false)] = 0xA4; // left Alt
        vkByScan[(0x38, true)] = 0xA5;  // right Alt (AltGr)
        vkByScan[(0x37, false)] = 0x6A; // number pad *
        vkByScan[(0x4A, false)] = 0x6D; // number pad -
        vkByScan[(0x4E, false)] = 0x6B; // number pad +
        vkByScan[(0x53, false)] = 0x6E; // number pad .
        vkByScan[(0x1C, true)] = 0x0D;  // number pad Enter
        vkByScan[(0x35, true)] = 0x6F;  // number pad /
        ushort[] f13To24 = [0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x6B, 0x6C, 0x6D, 0x6E, 0x76];
        for (var i = 0; i < f13To24.Length; i++)
        {
            vkByScan[(f13To24[i], false)] = (ushort)(0x7C + i);
        }

        ushort[] padDigits = [0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49];
        for (var i = 0; i < padDigits.Length; i++)
        {
            vkByScan[(padDigits[i], false)] = (ushort)(0x60 + i);
        }

        var table = new Dictionary<ushort, (ushort, ushort, bool)>();
        void Add(ushort code, ushort scan, bool extended)
        {
            if (code != 0 && !table.ContainsKey(code))
            {
                table[code] = (vkByScan.GetValueOrDefault((scan, extended)), scan, extended);
            }
        }

        // Keys Windows reports with each other's flags, and Print Screen, as its hook does.
        table[119] = (VkPause, 0x45, false);
        table[69] = (VkNumLock, 0x45, true);
        table[99] = (VkSnapshot, 0x37, true);
        foreach (var (scan, code) in Extended)
        {
            Add(code, scan, true);
        }

        for (ushort scan = 0x01; scan <= 0x58; scan++)
        {
            if (scan is <= 0x53 or 0x57 or 0x58)
            {
                Add(scan, scan, false);
            }
        }

        foreach (var (scan, code) in Base)
        {
            Add(code, scan, false);
        }

        return table;
    }

    private static Dictionary<ushort, (ushort, bool)> BuildVirtualKeyTable()
    {
        var table = new Dictionary<ushort, (ushort, bool)>
        {
            [0x08] = (0x0E, false), [0x09] = (0x0F, false), [0x0D] = (0x1C, false), [0x1B] = (0x01, false),
            [0x20] = (0x39, false), [0x14] = (0x3A, false), [0x91] = (0x46, false),
            [VkShift] = (0x2A, false), [VkControl] = (0x1D, false), [VkMenu] = (0x38, false),
            [0xA0] = (0x2A, false), [0xA1] = (0x36, false), [0xA2] = (0x1D, false), [0xA3] = (0x1D, true),
            [0xA4] = (0x38, false), [0xA5] = (0x38, true), [0x5B] = (0x5B, true), [0x5C] = (0x5C, true), [0x5D] = (0x5D, true),
            [0x21] = (0x49, true), [0x22] = (0x51, true), [0x23] = (0x4F, true), [0x24] = (0x47, true),
            [0x25] = (0x4B, true), [0x26] = (0x48, true), [0x27] = (0x4D, true), [0x28] = (0x50, true),
            [0x2D] = (0x52, true), [0x2E] = (0x53, true),
            [0xBA] = (0x27, false), [0xBB] = (0x0D, false), [0xBC] = (0x33, false), [0xBD] = (0x0C, false),
            [0xBE] = (0x34, false), [0xBF] = (0x35, false), [0xC0] = (0x29, false), [0xDB] = (0x1A, false),
            [0xDC] = (0x2B, false), [0xDD] = (0x1B, false), [0xDE] = (0x28, false), [0xE2] = (0x56, false),
            [0x6A] = (0x37, false), [0x6B] = (0x4E, false), [0x6D] = (0x4A, false), [0x6E] = (0x53, false), [0x6F] = (0x35, true),
            [0xAD] = (0x20, true), [0xAE] = (0x2E, true), [0xAF] = (0x30, true),
            [0xB0] = (0x19, true), [0xB1] = (0x10, true), [0xB2] = (0x24, true), [0xB3] = (0x22, true),
        };

        // Digits 0-9, letters A-Z (US positions), F1-F12 and the number pad.
        ushort[] digits = [0x0B, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A];
        for (var i = 0; i < 10; i++)
        {
            table[(ushort)(0x30 + i)] = (digits[i], false);
        }

        ushort[] letters =
        [
            0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26, 0x32,
            0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14, 0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C,
        ];
        for (var i = 0; i < 26; i++)
        {
            table[(ushort)(0x41 + i)] = (letters[i], false);
        }

        ushort[] functions = [0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x44, 0x57, 0x58];
        for (var i = 0; i < 12; i++)
        {
            table[(ushort)(0x70 + i)] = (functions[i], false);
        }

        ushort[] numpad = [0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49];
        for (var i = 0; i < 10; i++)
        {
            table[(ushort)(0x60 + i)] = (numpad[i], false);
        }

        return table;
    }
}
