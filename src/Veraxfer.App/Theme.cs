using System.Drawing;

namespace Veraxfer.App;

/// <summary>
/// Restrained palette: neutral surfaces, one accent hue. Links are told apart by
/// three shades of that hue plus a label. Warning and failure colours appear only on a problem.
/// </summary>
internal static class Theme
{
    public static readonly Color Background = Color.FromArgb(247, 247, 245);
    public static readonly Color Surface = Color.White;
    public static readonly Color Border = Color.FromArgb(226, 226, 222);
    public static readonly Color Text = Color.FromArgb(31, 35, 40);
    public static readonly Color Muted = Color.FromArgb(107, 114, 128);
    public static readonly Color Accent = Color.FromArgb(37, 99, 170);
    public static readonly Color NavSelected = Color.FromArgb(232, 238, 246);
    public static readonly Color CellEmpty = Color.FromArgb(236, 236, 232);
    public static readonly Color Warning = Color.FromArgb(180, 110, 20);
    public static readonly Color Failure = Color.FromArgb(185, 45, 45);

    /// <summary>Link shades: strongest for the first link, lighter for the next ones.</summary>
    public static Color LinkShade(int linkIndex) => linkIndex switch
    {
        0 => Accent,
        1 => Color.FromArgb(104, 148, 199),
        _ => Color.FromArgb(166, 192, 222),
    };

    public static readonly Font Body = new("Segoe UI", 9.5f);
    public static readonly Font Title = new("Segoe UI Semibold", 10.5f);
    public static readonly Font Small = new("Segoe UI", 8.5f);
    public static readonly Font Nav = new("Segoe UI", 10f);
    /// <summary>Fixed-width digits so speed numbers never jitter sideways.</summary>
    public static readonly Font Numbers = new("Consolas", 9.5f);
}
