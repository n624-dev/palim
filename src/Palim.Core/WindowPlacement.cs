namespace Palim.Core;

public static class WindowPlacement
{
    /// <summary>900×680 at the screen's scale.</summary>
    public static (int Width, int Height) Size(uint dpi) => ((int)(900 * dpi / 96.0), (int)(680 * dpi / 96.0));

    /// <summary>Never larger than, or outside, the area above the taskbar.</summary>
    public static (int X, int Y, int Width, int Height) Fit(uint dpi, int x, int y, int left, int top, int right, int bottom)
    {
        var (width, height) = Size(dpi);
        width = Math.Min(width, right - left);
        height = Math.Min(height, bottom - top);
        return (Math.Clamp(x, left, right - width), Math.Clamp(y, top, bottom - height), width, height);
    }
}
