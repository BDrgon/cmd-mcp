using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using static CmdMcp.Native;

namespace CmdMcp;

/// <summary>Capture the console window with PrintWindow.</summary>
internal static class Capture
{
    public const int MaxDimension = 8192;
    public const long MaxPixels = 16_000_000;
    public const int MaxPngBytes = 16_000_000;

    public static void Validate(int columns, int rows, List<long>? region, long scale)
    {
        if (scale is < 1 or > 4)
            throw new ToolError("scale must be an integer in 1..4");
        if (region is not null)
        {
            if (region.Count != 4)
                throw new ToolError("region must be [x,y,width,height] integers");
            long x = region[0], y = region[1], width = region[2], height = region[3];
            if (x < 0 || y < 0 || width < 1 || height < 1 || x + width > columns || y + height > rows)
                throw new ToolError("region must be inside the terminal, with positive dimensions");
        }
    }

    private static void CheckSize(long width, long height)
    {
        if (Math.Min(width, height) < 1 || Math.Max(width, height) > MaxDimension || width * height > MaxPixels)
            throw new ToolError("capture exceeds 8192 pixels per side or 16000000 total pixels");
    }

    public static (byte[] Png, Dictionary<string, object?> Metadata) Take(
        IntPtr hwnd, IntPtr outputHandle, int columns, int rows, List<long>? region, int scale, long revision)
    {
        Validate(columns, rows, region, scale);
        if (!IsWindow(hwnd) || ClassName(hwnd) != "ConsoleWindowClass")
            throw new ToolError("The native terminal window is unavailable");
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwRestore);
        else if (!IsWindowVisible(hwnd))
            ShowWindow(hwnd, SwShowNoActivate);
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
            throw new ToolError("The native terminal window must be visible to capture it");

        if (!GetCurrentConsoleFont(outputHandle, false, out var font))
            throw new ToolError("Cannot read native console font metrics");
        if (!GetConsoleScreenBufferInfo(outputHandle, out var info))
            throw new ToolError("Cannot read native console viewport");

        int cw = font.Size.X, ch = font.Size.Y;
        if (cw <= 0 || ch <= 0)
            throw new ToolError("Invalid native console font metrics");

        GetWindowRect(hwnd, out var bounds);
        int ww = bounds.Right - bounds.Left, wh = bounds.Bottom - bounds.Top;
        CheckSize(ww, wh);

        var origin = new Native.Point();
        ClientToScreen(hwnd, ref origin);
        int ox = origin.X - bounds.Left, oy = origin.Y - bounds.Top;
        GetClientRect(hwnd, out var client);

        int cropX = 0, cropY = 0, cropW = ww, cropH = wh;
        if (region is not null)
        {
            int x = (int)region[0], y = (int)region[1], width = (int)region[2], height = (int)region[3];
            var viewport = info.Window;
            int vw = viewport.Right - viewport.Left + 1;
            int vh = viewport.Bottom - viewport.Top + 1;
            if (x < 0 || y < 0 || x + width > vw || y + height > vh)
                throw new ToolError("region is outside the visible console viewport; enlarge or scroll the window");
            cropX = ox + x * cw;
            cropY = oy + y * ch;
            cropW = width * cw;
            cropH = height * ch;
            if (cropX < ox || cropY < oy || cropX + cropW > ox + client.Right || cropY + cropH > oy + client.Bottom)
                throw new ToolError("region is clipped by the native window client area");
        }
        CheckSize((long)cropW * scale, (long)cropH * scale);

        using var windowBitmap = new Bitmap(ww, wh, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(windowBitmap))
        {
            IntPtr hdc = g.GetHdc();
            try
            {
                if (!PrintWindow(hwnd, hdc, PwRenderFullContent))
                    throw new ToolError("Native PrintWindow capture failed; no synthetic fallback is available");
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        GetWindowRect(hwnd, out var after);
        if (after.Left != bounds.Left || after.Top != bounds.Top || after.Right != bounds.Right || after.Bottom != bounds.Bottom)
            throw new ToolError("Terminal window moved or resized during capture; retry");

        Bitmap resultBitmap = windowBitmap;
        Bitmap? cropped = null;
        Bitmap? scaled = null;
        try
        {
            if (cropX != 0 || cropY != 0 || cropW != ww || cropH != wh)
            {
                cropped = windowBitmap.Clone(new Rectangle(cropX, cropY, cropW, cropH), windowBitmap.PixelFormat);
                resultBitmap = cropped;
            }
            if (scale != 1)
            {
                scaled = new Bitmap(cropW * scale, cropH * scale, PixelFormat.Format32bppRgb);
                using var sg = Graphics.FromImage(scaled);
                sg.InterpolationMode = InterpolationMode.NearestNeighbor;
                sg.PixelOffsetMode = PixelOffsetMode.Half;
                sg.DrawImage(resultBitmap, new Rectangle(0, 0, scaled.Width, scaled.Height),
                    new Rectangle(0, 0, resultBitmap.Width, resultBitmap.Height), GraphicsUnit.Pixel);
                resultBitmap = scaled;
            }

            using var ms = new MemoryStream();
            resultBitmap.Save(ms, ImageFormat.Png);
            byte[] png = ms.ToArray();
            if (png.Length > MaxPngBytes)
                throw new ToolError("encoded PNG exceeds 16000000 bytes; reduce region or scale");

            var metadata = new Dictionary<string, object?>
            {
                ["source"] = "native-window",
                ["capture_method"] = "PrintWindow",
                ["hwnd"] = hwnd.ToInt64(),
                ["window_title"] = WindowText(hwnd),
                ["window_width"] = ww,
                ["window_height"] = wh,
                ["pixel_width"] = resultBitmap.Width,
                ["pixel_height"] = resultBitmap.Height,
                ["scale"] = scale,
                ["cell_width"] = cw,
                ["cell_height"] = ch,
                ["client_origin"] = new[] { ox, oy },
                ["viewport"] = new Dictionary<string, int>
                {
                    ["x"] = info.Window.Left,
                    ["y"] = info.Window.Top,
                    ["width"] = info.Window.Right - info.Window.Left + 1,
                    ["height"] = info.Window.Bottom - info.Window.Top + 1,
                },
                ["crop_pixels"] = new[] { cropX, cropY, cropW, cropH },
                ["region"] = region is null ? null : new Dictionary<string, long>
                {
                    ["x"] = region[0], ["y"] = region[1], ["width"] = region[2], ["height"] = region[3],
                },
                ["columns"] = columns,
                ["rows"] = rows,
                ["revision"] = revision,
                ["mime_type"] = "image/png",
            };
            return (png, metadata);
        }
        finally
        {
            scaled?.Dispose();
            cropped?.Dispose();
        }
    }
}
