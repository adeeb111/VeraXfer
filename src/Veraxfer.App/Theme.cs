using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Veraxfer.App;

/// <summary>
/// VeraXfer's visual system. Ink sidebar, airy content, one indigo accent for actions,
/// and a fixed colour per network link (indigo, teal, amber) used everywhere that link
/// appears: segment map, lanes, legends. Status colours appear only on a state.
/// </summary>
internal static class Theme
{
    // Surfaces
    public static readonly Color Sidebar = Color.FromArgb(11, 18, 32);
    public static readonly Color SidebarHover = Color.FromArgb(22, 32, 52);
    public static readonly Color SidebarSelected = Color.FromArgb(32, 40, 78);
    public static readonly Color SidebarText = Color.FromArgb(203, 213, 225);
    public static readonly Color SidebarMuted = Color.FromArgb(100, 116, 139);
    public static readonly Color Background = Color.FromArgb(243, 245, 250);
    public static readonly Color Surface = Color.White;
    public static readonly Color SurfaceHover = Color.FromArgb(249, 250, 253);
    public static readonly Color Border = Color.FromArgb(228, 231, 240);
    public static readonly Color Shadow = Color.FromArgb(15, 23, 42);

    // Text
    public static readonly Color Text = Color.FromArgb(15, 23, 42);
    public static readonly Color Muted = Color.FromArgb(100, 116, 139);

    // Accent and states
    public static readonly Color Accent = Color.FromArgb(91, 91, 247);
    public static readonly Color AccentHover = Color.FromArgb(74, 74, 226);
    public static readonly Color AccentPressed = Color.FromArgb(60, 60, 200);
    public static readonly Color AccentTint = Color.FromArgb(238, 238, 255);
    public static readonly Color Success = Color.FromArgb(21, 128, 61);
    public static readonly Color SuccessTint = Color.FromArgb(220, 252, 231);
    public static readonly Color Warning = Color.FromArgb(180, 83, 9);
    public static readonly Color WarningTint = Color.FromArgb(254, 243, 199);
    public static readonly Color Failure = Color.FromArgb(185, 28, 28);
    public static readonly Color FailureTint = Color.FromArgb(254, 226, 226);
    public static readonly Color CellEmpty = Color.FromArgb(232, 235, 244);
    /// <summary>Table header strip and quiet fills inside white cards.</summary>
    public static readonly Color SurfaceSunken = Color.FromArgb(248, 249, 252);
    /// <summary>Hairline between rows.</summary>
    public static readonly Color RowLine = Color.FromArgb(241, 243, 248);
    /// <summary>Selected row: a softer step than AccentTint so text stays crisp.</summary>
    public static readonly Color RowSelected = Color.FromArgb(240, 240, 255);

    // Compatibility names used across views.
    public static Color NavSelected => AccentTint;

    /// <summary>One colour per link, stable everywhere: indigo, teal, amber.</summary>
    public static Color LinkShade(int linkIndex) => (linkIndex % 3) switch
    {
        0 => Color.FromArgb(91, 91, 247),
        1 => Color.FromArgb(13, 175, 160),
        _ => Color.FromArgb(240, 150, 20),
    };

    private static string Family(params string[] names)
    {
        using var installed = new InstalledFontCollection();
        foreach (var n in names)
            if (installed.Families.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))) return n;
        return "Segoe UI";
    }

    // ---- Type: AdeeboMeter's exact Barlow set (assets\fonts, SIL OFL 1.1) ----
    // Barlow SemiBold for the writing, Barlow Bold for labels and buttons, Barlow Semi Condensed Bold for headings and
    // big numbers - one step heavier than a browser would use, because Windows draws Barlow thinner. The digits in these
    // files are fixed-width, so live speeds never jitter sideways. Loaded once from the exe into this process only.
    [DllImport("gdi32.dll")] private static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, out uint pcFonts);

    private static PrivateFontCollection? _brand;
    private static string _uiFam = "Segoe UI", _uiSemi = "Segoe UI", _uiDisp = "Segoe UI";
    private static FontStyle _uiFamStyle = FontStyle.Regular, _uiSemiStyle = FontStyle.Bold, _uiDispStyle = FontStyle.Bold;

    private static bool LoadBrand()
    {
        if (_brand != null) return true;
        try
        {
            var asm = typeof(Theme).Assembly;
            var pfc = new PrivateFontCollection();
            foreach (var w in new[] { "Barlow-SemiBold", "Barlow-Bold", "BarlowSemiCondensed-SemiBold", "BarlowSemiCondensed-Bold" })
                try   /* each font on its own: a damaged one never takes the others with it */
                {
                    using var rs = asm.GetManifestResourceStream("VeraXfer.font." + w);
                    if (rs == null) continue;
                    using var ms = new MemoryStream(); rs.CopyTo(ms); var data = ms.ToArray();
                    var mem = Marshal.AllocCoTaskMem(data.Length);   /* kept for the process lifetime: GDI+ and GDI read from it */
                    Marshal.Copy(data, 0, mem, data.Length);
                    pfc.AddMemoryFont(mem, data.Length);
                    AddFontMemResourceEx(mem, (uint)data.Length, IntPtr.Zero, out _);   /* same font for GDI (TextRenderer, labels, text boxes) */
                }
                catch { /* GDI+ reports a bad font file as OutOfMemoryException too */ }
            _brand = pfc;
            foreach (var f in pfc.Families)
            {
                if (f.Name == "Barlow SemiBold") { _uiFam = f.Name; _uiFamStyle = FontStyle.Regular; }
                else if (f.Name == "Barlow Bold") { _uiSemi = f.Name; _uiSemiStyle = FontStyle.Regular; }
                else if (f.Name == "Barlow Semi Condensed" && f.IsStyleAvailable(FontStyle.Bold)) { _uiDisp = f.Name; _uiDispStyle = FontStyle.Bold; }
            }
            // one missing weight borrows its neighbour, so the type stays one family
            if (_uiSemi == "Segoe UI" && _uiFam != "Segoe UI") { _uiSemi = _uiFam; _uiSemiStyle = FontStyle.Bold; }
            if (_uiDisp == "Segoe UI" && _uiSemi != "Segoe UI") { _uiDisp = _uiSemi; _uiDispStyle = _uiSemiStyle; }
            return true;
        }
        catch { _uiFam = _uiSemi = _uiDisp = "Segoe UI"; _uiFamStyle = FontStyle.Regular; _uiSemiStyle = _uiDispStyle = FontStyle.Bold; return false; }
    }

    private static Font Ui(string fam, float pt, FontStyle st)
    {
        if (_brand != null) foreach (var f in _brand.Families) if (f.Name == fam) return new Font(f, pt, st);
        return new Font(fam, pt, st);
    }

    private static readonly bool _loaded = LoadBrand();
    public static readonly string IconFamily = Family("Segoe Fluent Icons", "Segoe MDL2 Assets");
    /// <summary>True when Barlow came from the exe (the smoke test reports it).</summary>
    public static bool BrandFontsLoaded => _loaded && _uiFam.StartsWith("Barlow", StringComparison.Ordinal);

    // Barlow is narrower than Segoe UI, so sizes sit half a point up to keep the same reading size.
    public static readonly Font Body = Ui(_uiFam, 10.25f, _uiFamStyle);
    public static readonly Font BodyStrong = Ui(_uiSemi, 10f, _uiSemiStyle);
    public static readonly Font Small = Ui(_uiFam, 9.5f, _uiFamStyle);
    public static readonly Font Nav = Ui(_uiSemi, 10.25f, _uiSemiStyle);
    public static readonly Font Title = Ui(_uiDisp, 12f, _uiDispStyle);
    public static readonly Font PageTitle = Ui(_uiDisp, 19f, _uiDispStyle);
    public static readonly Font Big = Ui(_uiDisp, 23f, _uiDispStyle);
    public static readonly Font Brand = Ui(_uiDisp, 15f, _uiDispStyle);
    /// <summary>Live numbers: Barlow's fixed-width digits, not monospace.</summary>
    public static readonly Font Numbers = Ui(_uiSemi, 10f, _uiSemiStyle);
    public static readonly Font NumbersBig = Ui(_uiDisp, 19f, _uiDispStyle);
    /// <summary>Monospace only for code, hashes and paths.</summary>
    public static readonly Font Mono = new(Family("Cascadia Mono", "Consolas"), 9f);
    /// <summary>Rail labels, column headers and small caps labels.</summary>
    public static readonly Font Tiny = Ui(_uiSemi, 7.75f, _uiSemiStyle);
    public static readonly Font Icon = new(IconFamily, 11f);
    public static readonly Font IconRail = new(IconFamily, 13f);
    public static readonly Font IconSmall = new(IconFamily, 9f);

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        if (radius <= 0) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>
    /// Two-layer depth like a real light: a tight contact shadow right under the edge plus a wide, very soft
    /// ambient one that drops a little lower. Offset downward, never a halo.
    /// </summary>
    public static void SoftShadow(Graphics g, RectangleF r, float radius, float lift = 1f)
    {
        // ambient: wide and faint, pushed down
        for (var i = 0; i < 6; i++)
        {
            var spread = (2 + i * 2.2f) * lift;
            using var path = Rounded(new RectangleF(r.X - spread / 2, r.Y + spread * 0.55f, r.Width + spread, r.Height + spread * 0.5f), radius + spread / 2);
            using var brush = new SolidBrush(Color.FromArgb((int)(Math.Max(1, 6 - i) * lift), Shadow));
            g.FillPath(brush, path);
        }
        // contact: tight and slightly darker
        using var contact = Rounded(new RectangleF(r.X, r.Y + 1, r.Width, r.Height), radius);
        using var cb = new SolidBrush(Color.FromArgb(14, Shadow));
        g.FillPath(cb, contact);
    }

    /// <summary>Windows 11 window chrome: rounded corners and a caption that matches the page, so the window reads as one surface.</summary>
    /// <summary>The VeraXfer icon (every size from 16 to 256), for windows, the tray and notifications.</summary>
    public static readonly Icon AppIcon = LoadIcon();

    private static Icon LoadIcon()
    {
        using var s = typeof(Theme).Assembly.GetManifestResourceStream("VeraXfer.icon");
        return s != null ? new Icon(s) : SystemIcons.Application;
    }

    public static void ApplyChrome(Form form, Color caption)
    {
        form.Icon = AppIcon;
        form.HandleCreated += (_, _) =>
        {
            try
            {
                var round = 2; /* DWMWCP_ROUND */
                /* Best effort: older Windows simply ignores these. */
                _ = DwmSetWindowAttribute(form.Handle, 33, ref round, sizeof(int));
                var c = caption.R | (caption.G << 8) | (caption.B << 16);
                _ = DwmSetWindowAttribute(form.Handle, 35, ref c, sizeof(int)); /* DWMWA_CAPTION_COLOR (Windows 11) */
                var text = Text.R | (Text.G << 8) | (Text.B << 16);
                _ = DwmSetWindowAttribute(form.Handle, 36, ref text, sizeof(int)); /* DWMWA_TEXT_COLOR */
            }
            catch (Exception) { /* older Windows: square corners, default caption */ }
        };
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>Icon glyphs from the Windows icon font (Segoe Fluent Icons / MDL2), one family everywhere.</summary>
internal static class Glyph
{
    public const string Download = "";
    public const string Upload = "";
    public const string Folder = "";
    public const string Globe = "";
    public const string Cloud = "";
    public const string History = "";
    public const string Settings = "";
    public const string More = "";
    public const string Import = "";
    public const string Pause = "";
    public const string Play = "";
    public const string Check = "";
    public const string Cancel = "";
    public const string Info = "";
    public const string Shield = "";
    public const string Lock = "\uE72E";
    public const string List = "\uE8FD";
    public const string Sync = "\uE895";
    public const string Terminal = "\uE756";
    public const string Edit = "\uE70F";
    public const string Eye = "\uE890";
    public const string Delete = "\uE74D";
    public const string Star = "\uE734";
    public const string NewFolder = "\uE8F4";
    public const string Rename = "\uE8AC";
    public const string Copy = "\uE8C8";
    public const string Refresh = "\uE72C";
    public const string Add = "\uE710";
    public const string ChevronDown = "\uE70D";
    public const string ChevronUp = "\uE70E";
    public const string Up = "\uE74A";
    public const string Link = "\uE71B";
    public const string Server = "\uE968";
    public const string Pc = "\uE7F8";
    public const string Stop = "\uE71A";
    public const string Filter = "\uE71C";
    public const string Search = "\uE721";
    public const string Gauge = "\uEC4A";
    public const string Compare = "\uE8F9";
    public const string Chat = "\uE8BD";
    public const string Certificate = "\uEB95";
    public const string Network = "\uE968";
    public const string Remote = "\uE8AF";
}
