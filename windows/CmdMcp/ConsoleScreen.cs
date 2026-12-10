using static CmdMcp.Native;

namespace CmdMcp;

internal sealed class ScreenData
{
    public int Columns, Rows;
    public CharInfo[] Cells = [];
    public short CursorX, CursorY;
    public bool CursorVisible;
    public SmallRect Window;
    public Coord BufferSize;
    public ushort DefaultAttributes = 0x07;
    public int Hash;
}

/// <summary>Read the visible console and its scrollback.</summary>
internal static class ConsoleScreen
{
    public static IntPtr OpenOutput() =>
        CreateFileW("CONOUT$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    private static readonly string[] AnsiNames =
    {
        "black", "blue", "green", "cyan", "red", "magenta", "brown", "white",
        "brightblack", "brightblue", "brightgreen", "brightcyan", "brightred", "brightmagenta", "brightbrown", "brightwhite",
    };

    /// <summary>Open the active screen buffer each time because it can change.</summary>
    public static ScreenData? Read(ushort defaultAttributes)
    {
        IntPtr h = OpenOutput();
        if (h == new IntPtr(-1) || h == IntPtr.Zero) return null;
        try
        {
            if (!GetConsoleScreenBufferInfo(h, out var info)) return null;
            int cols = info.Window.Right - info.Window.Left + 1, rows = info.Window.Bottom - info.Window.Top + 1;
            if (cols < 1 || rows < 1) return null;
            var cells = new CharInfo[cols * rows];
            if (!ReadBands(h, cells, cols, info.Window.Left, info.Window.Top, rows)) return null;
            GetConsoleCursorInfo(h, out var cursor);
            var screen = new ScreenData
            {
                Columns = cols, Rows = rows, Cells = cells, Window = info.Window, BufferSize = info.Size,
                CursorX = (short)(info.Cursor.X - info.Window.Left), CursorY = (short)(info.Cursor.Y - info.Window.Top),
                CursorVisible = cursor.Visible, DefaultAttributes = defaultAttributes,
            };
            var hash = new HashCode();
            foreach (var c in cells) { hash.Add(c.Char); hash.Add(c.Attributes); }
            hash.Add(screen.CursorX); hash.Add(screen.CursorY); hash.Add(screen.CursorVisible);
            hash.Add(cols); hash.Add(rows);
            screen.Hash = hash.ToHashCode();
            return screen;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>Read groups of rows because ReadConsoleOutputW fails on very large regions.</summary>
    private static bool ReadBands(IntPtr h, CharInfo[] dest, int cols, int left, int top, int rows)
    {
        int band = Math.Max(1, 8000 / cols);
        for (int y = 0; y < rows; y += band)
        {
            int n = Math.Min(band, rows - y);
            var chunk = new CharInfo[cols * n];
            var region = new SmallRect { Left = (short)left, Top = (short)(top + y), Right = (short)(left + cols - 1), Bottom = (short)(top + y + n - 1) };
            if (!ReadConsoleOutputW(h, chunk, new Coord((short)cols, (short)n), new Coord(0, 0), ref region)) return false;
            Array.Copy(chunk, 0, dest, y * cols, chunk.Length);
        }
        return true;
    }

    /// <summary>Read up to count lines above the window, oldest first.</summary>
    public static string[] History(ScreenData screen, int count)
    {
        int available = screen.Window.Top;
        int n = Math.Min(count, available);
        if (n <= 0) return [];
        IntPtr h = OpenOutput();
        if (h == new IntPtr(-1) || h == IntPtr.Zero) return [];
        try
        {
            var cells = new CharInfo[screen.Columns * n];
            if (!ReadBands(h, cells, screen.Columns, screen.Window.Left, available - n, n)) return [];
            return Lines(cells, screen.Columns, n);
        }
        finally { CloseHandle(h); }
    }

    public static string[] Lines(CharInfo[] cells, int cols, int rows)
    {
        var lines = new string[rows];
        var sb = new System.Text.StringBuilder(cols);
        for (int y = 0; y < rows; y++)
        {
            sb.Clear();
            for (int x = 0; x < cols; x++)
            {
                var c = cells[y * cols + x];
                if ((c.Attributes & 0x200) != 0) continue; // Omit the second half of a wide character, as in version 0.2.
                sb.Append(c.Char == 0 ? ' ' : (char)c.Char);
            }
            lines[y] = sb.ToString();
        }
        return lines;
    }

    public static List<List<Dictionary<string, object?>>> CellRows(ScreenData s, int x, int y, int width, int height)
    {
        var rows = new List<List<Dictionary<string, object?>>>(height);
        int defFg = s.DefaultAttributes & 0xF, defBg = (s.DefaultAttributes >> 4) & 0xF;
        for (int row = y; row < y + height; row++)
        {
            var line = new List<Dictionary<string, object?>>(width);
            for (int col = x; col < x + width; col++)
            {
                var c = s.Cells[row * s.Columns + col];
                int fg = c.Attributes & 0xF, bg = (c.Attributes >> 4) & 0xF;
                bool reverse = (c.Attributes & 0x4000) != 0;
                bool trailing = (c.Attributes & 0x200) != 0;
                line.Add(new Dictionary<string, object?>
                {
                    ["data"] = trailing ? "" : (c.Char == 0 ? " " : ((char)c.Char).ToString()),
                    ["fg"] = fg == defFg ? "default" : AnsiNames[fg],
                    ["bg"] = bg == defBg ? "default" : AnsiNames[bg],
                    ["bold"] = false, ["italics"] = false,
                    ["underscore"] = (c.Attributes & 0x8000) != 0,
                    ["strikethrough"] = false, ["reverse"] = reverse, ["blink"] = false,
                });
            }
            rows.Add(line);
        }
        return rows;
    }
}
