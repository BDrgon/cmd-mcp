using static CmdMcp.Native;

namespace CmdMcp;

/// <summary>
/// Convert text, key names, and events to Windows console input records.
/// Use the same validation and error messages as version 0.2.
/// </summary>
internal static class KeyEncoder
{
    private const uint Shift = 0x10, LeftCtrl = 0x08, LeftAlt = 0x02, Enhanced = 0x100;
    private static readonly Dictionary<string, ushort> Named = new()
    {
        ["enter"] = 13, ["tab"] = 9, ["backspace"] = 8, ["escape"] = 27, ["esc"] = 27, ["space"] = 32,
        ["pageup"] = 33, ["pagedown"] = 34, ["end"] = 35, ["home"] = 36, ["left"] = 37, ["up"] = 38,
        ["right"] = 39, ["down"] = 40, ["insert"] = 45, ["delete"] = 46,
    };
    private static readonly HashSet<string> Navigation = new() { "pageup", "pagedown", "end", "home", "left", "up", "right", "down", "insert", "delete" };
    private static readonly HashSet<string> VtKnown = new()
    {
        "up", "down", "right", "left", "home", "end", "insert", "delete", "pageup", "pagedown",
        "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12",
        "tab", "enter", "backspace", "escape", "esc", "space",
    };

    public static bool IsInterrupt(string key)
    {
        var parts = key.ToLowerInvariant().Split('+');
        return parts.Length == 2 && parts[0] == "ctrl" && parts[1] == "c";
    }

    public static InputRecord[] FromKey(string key)
    {
        var parts = key.ToLowerInvariant().Split('+');
        string basis = parts[^1];
        var mods = new HashSet<string>(parts[..^1]);
        if (!mods.IsSubsetOf(new[] { "ctrl", "alt", "shift" }))
            throw new ToolError("Modifiers: ctrl, alt, shift");
        bool known = VtKnown.Contains(basis) || basis.Length == 1;
        if (!known) throw new ToolError($"Unknown key: {key}");

        string? single = basis switch
        {
            "enter" => "\r", "tab" => "\t", "backspace" => "\b", "escape" or "esc" => "\x1b", "space" => " ",
            _ => basis.Length == 1 ? basis : null,
        };
        // Accept Ctrl only with A-Z and @ [ \ ] ^ _.
        if (mods.Contains("ctrl") && single is not null && !Navigation.Contains(basis))
        {
            char u = char.ToUpperInvariant(single[0]);
            if (single.Length != 1 || u < 64 || u > 95)
                throw new ToolError("Ctrl requires A-Z or @ [ \\ ] ^ _; use raw input for other protocols");
        }

        ushort vk;
        if (Named.TryGetValue(basis, out var named)) vk = named;
        else if (basis.Length >= 2 && basis[0] == 'f' && int.TryParse(basis.AsSpan(1), out int n) && n >= 1 && n <= 24) vk = (ushort)(111 + n);
        else
        {
            if (basis.Length != 1 || basis[0] > 127) throw new ToolError($"Unknown key: {key}");
            short mapped = VkKeyScanW(basis[0]);
            if (mapped == -1) throw new ToolError($"Unknown key: {key}");
            vk = (ushort)(mapped & 255);
            if ((mapped & 256) != 0) mods.Add("shift");
        }

        char ch = single is not null ? single[0] : '\0';
        if (basis == "enter") ch = '\r';
        else if (basis == "backspace") ch = '\b';
        if (mods.Contains("ctrl") && ch != '\0') ch = (char)(char.ToUpperInvariant(ch) & 31);
        else if (mods.Contains("shift") && ch != '\0') ch = char.ToUpperInvariant(ch);

        uint state = (mods.Contains("shift") ? Shift : 0) | (mods.Contains("ctrl") ? LeftCtrl : 0) | (mods.Contains("alt") ? LeftAlt : 0);
        if (Navigation.Contains(basis)) state |= Enhanced;
        return Pair(vk, (ushort)MapVirtualKeyW(vk, 0), ch, state, 1);
    }

    public static InputRecord[] FromText(string text)
    {
        var records = new List<InputRecord>(text.Length * 2);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' || c == '\n') // Treat CRLF as one Enter and LF as a line break.
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                records.AddRange(Pair(13, (ushort)MapVirtualKeyW(13, 0), '\r', 0, 1));
                continue;
            }
            ushort vk = 0; uint state = 0;
            if (c < 128)
            {
                short mapped = VkKeyScanW(c);
                if (mapped != -1)
                {
                    vk = (ushort)(mapped & 255);
                    if ((mapped & 256) != 0) state |= Shift;
                    if ((mapped & 512) != 0) state |= LeftCtrl;
                    if ((mapped & 1024) != 0) state |= LeftAlt;
                }
            }
            records.AddRange(Pair(vk, vk == 0 ? (ushort)0 : (ushort)MapVirtualKeyW(vk, 0), c, state, 1));
        }
        return records.ToArray();
    }

    /// <summary>Write explicit records {vk,scan,char,down,state,repeat} as given.</summary>
    public static InputRecord[] FromEvents(IReadOnlyList<Dictionary<string, long>> events)
    {
        var records = new InputRecord[events.Count];
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            foreach (var k in e.Keys)
                if (k is not ("vk" or "scan" or "char" or "down" or "state" or "repeat"))
                    throw new ToolError("Event fields: vk, scan, char, down, state, repeat");
            long Get(string k, long d) => e.TryGetValue(k, out var v) ? v : d;
            long vk = Get("vk", 0), scan = Get("scan", 0), chr = Get("char", 0), down = Get("down", 1), state = Get("state", 0), repeat = Get("repeat", 1);
            foreach (var v in new[] { vk, scan, chr, down, state, repeat })
                if (v < 0 || v > 65535) throw new ToolError("Event values must be integers in 0..65535");
            if (down is not (0 or 1) || repeat < 1) throw new ToolError("down is 0/1, repeat is 1..65535");
            records[i] = Key(down == 1, (ushort)repeat, (ushort)vk, (ushort)scan, (char)chr, (uint)state);
        }
        return records;
    }

    private static InputRecord[] Pair(ushort vk, ushort scan, char ch, uint state, ushort repeat) =>
        new[] { Key(true, repeat, vk, scan, ch, state), Key(false, repeat, vk, scan, ch, state) };

    private static InputRecord Key(bool down, ushort repeat, ushort vk, ushort scan, char ch, uint state)
    {
        var r = new InputRecord { EventType = 1 };
        r.Key = new KeyEventRecord { KeyDown = down ? 1 : 0, RepeatCount = repeat, VirtualKeyCode = vk, VirtualScanCode = scan, UnicodeChar = ch, ControlKeyState = state };
        return r;
    }

    public static InputRecord Mouse(short x, short y, uint buttons, uint controlState, uint flags)
    {
        var r = new InputRecord { EventType = 2 };
        r.Mouse = new MouseEventRecord { Position = new Coord(x, y), ButtonState = buttons, ControlKeyState = controlState, EventFlags = flags };
        return r;
    }
}
