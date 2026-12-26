using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace Nexus.App.Controls;

// Every colour in the app comes from here: one seed, light or dark, computed in OKLCH.
// The accent (P) is for the main action and things that need the user. Nothing else.
public static class Theme
{
    public static readonly (string Hex, string Name, string Shape)[] Seeds =
        [("#1463E0", "Blue", "cookie9"), ("#0B7A53", "Green", "clover4"), ("#C2410C", "Rust", "pentagon"), ("#5B6066", "Graphite", "pixel")];

    public static bool IsDark { get; private set; }

    public static void Apply(Application app, string theme, string seedHex)
    {
        app.RequestedThemeVariant = theme switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };
        IsDark = app.ActualThemeVariant == ThemeVariant.Dark;
        if (!Color.TryParse(seedHex, out var seed)) seed = Color.Parse(Seeds[0].Hex);
        foreach (var (key, color) in Tokens(seed, IsDark)) app.Resources[key] = new SolidColorBrush(color);
        // The built-in Fluent text box, combo box and scroll bar read their own keys.
        foreach (var (key, token) in Fluent) app.Resources[key] = app.Resources[token];
    }

    private static readonly Dictionary<string, string> Fluent = Build();

    private static Dictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>
        {
            ["TextControlPlaceholderForeground"] = "Ink3", ["TextControlPlaceholderForegroundPointerOver"] = "Ink3", ["TextControlPlaceholderForegroundFocused"] = "Ink3",
            ["ComboBoxDropDownBackground"] = "Bg", ["ComboBoxDropDownBorderBrush"] = "Line2", ["ComboBoxDropDownGlyphForeground"] = "Ink2",
            ["ComboBoxItemBackgroundPointerOver"] = "S2", ["ComboBoxItemBackgroundPressed"] = "S3",
            ["ComboBoxItemBackgroundSelected"] = "S2", ["ComboBoxItemBackgroundSelectedPointerOver"] = "S3", ["ComboBoxItemBackgroundSelectedPressed"] = "S3",
            ["ComboBoxItemBackgroundSelectedUnfocused"] = "S2",
            ["ScrollBarThumbFill"] = "Line2", ["ScrollBarPanningThumbBackground"] = "Line2",
        };
        foreach (var state in new[] { "", "PointerOver", "Focused", "Pressed" })
        {
            map["TextControlBackground" + state] = map["ComboBoxBackground" + state] = "Bg";
            map["TextControlForeground" + state] = map["ComboBoxForeground" + state] = map["ComboBoxItemForeground" + state] = "Ink";
            map["TextControlBorderBrush" + state] = map["ComboBoxBorderBrush" + state] = state == "Focused" ? "P" : "Line2";
            map["ComboBoxItemForegroundSelected" + state] = "Ink";
        }
        return map;
    }

    public static Dictionary<string, Color> Tokens(Color seed, bool dark)
    {
        var (_, c, h) = ToOklch(seed);
        Color Pick(double ll, double lc, double lh, double dl, double dc, double dh, double la = 1, double da = 1) =>
            dark ? FromOklch(dl, dc, dh, da) : FromOklch(ll, lc, lh, la);
        var ink = Pick(.19, .006, 260, .955, .003, 260);
        var err = Pick(.52, .19, 27, .76, .14, 27);
        var add = Pick(.47, .11, 155, .82, .12, 155);
        return new()
        {
            ["Bg"] = Pick(.985, .002, h, .155, .005, h), ["S1"] = Pick(.967, .003, h, .185, .006, h),
            ["S2"] = Pick(.94, .004, h, .22, .007, h), ["S3"] = Pick(.905, .005, h, .27, .008, h),
            ["Ink"] = ink, ["Ink2"] = Pick(.40, .008, 260, .77, .006, 260), ["Ink3"] = Pick(.485, .008, 260, .68, .007, 260),
            ["Line"] = Pick(.885, .004, 260, .275, .007, 260), ["Line2"] = Pick(.61, .008, 260, .51, .009, 260),
            ["P"] = Pick(.53, c, h, .77, c * .8, h), ["PHover"] = Pick(.47, c, h, .82, c * .7, h),
            ["OnP"] = Pick(.99, 0, 0, .17, .02, 260), ["Err"] = err, ["Add"] = add,
            ["ErrBg"] = Fade(err, .12), ["AddBg"] = Fade(add, .13), ["Hover"] = Fade(ink, .09), ["InnerLine"] = Fade(ink, .14),
            ["GlassTint"] = Pick(.995, 0, 0, .25, .008, h, .72, .68), ["Selection"] = Fade(Pick(.53, c, h, .77, c * .8, h), .3),
        };
    }

    private static Color Fade(Color c, double a) => new((byte)(a * 255), c.R, c.G, c.B);

    public static double Contrast(Color a, Color b)
    {
        static double L(Color c) => .2126 * Lin(c.R) + .7152 * Lin(c.G) + .0722 * Lin(c.B);
        var (x, y) = (L(a), L(b));
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }

    private static double Lin(byte v) { var s = v / 255.0; return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4); }

    private static (double L, double C, double H) ToOklch(Color x)
    {
        double r = Lin(x.R), g = Lin(x.G), b = Lin(x.B);
        double l = Math.Cbrt(.4122214708 * r + .5363325363 * g + .0514459929 * b),
               m = Math.Cbrt(.2119034982 * r + .6806995451 * g + .1073969566 * b),
               s = Math.Cbrt(.0883024619 * r + .2817188376 * g + .6299787005 * b);
        double a = 1.9779984951 * l - 2.428592205 * m + .4505937099 * s, bb = .0259040371 * l + .7827717662 * m - .808675766 * s;
        return (.2104542553 * l + .793617785 * m - .0040720468 * s, Math.Sqrt(a * a + bb * bb), Math.Atan2(bb, a) * 180 / Math.PI);
    }

    // Lowers chroma until the colour fits sRGB, so lightness (and contrast) is kept.
    private static Color FromOklch(double L, double C, double H, double alpha = 1)
    {
        for (; ; C *= .96)
        {
            double a = C * Math.Cos(H * Math.PI / 180), b = C * Math.Sin(H * Math.PI / 180);
            double l = Math.Pow(L + .3963377774 * a + .2158037573 * b, 3), m = Math.Pow(L - .1055613458 * a - .0638541728 * b, 3),
                   s = Math.Pow(L - .0894841775 * a - 1.291485548 * b, 3);
            double r = 4.0767416621 * l - 3.3077115913 * m + .2309699292 * s, g = -1.2684380046 * l + 2.6097574011 * m - .3413193965 * s,
                   bl = -.0041960863 * l - .7034186147 * m + 1.707614701 * s;
            if (C > .001 && (Math.Min(r, Math.Min(g, bl)) < -.0005 || Math.Max(r, Math.Max(g, bl)) > 1.0005)) continue;
            static byte B(double v) { v = Math.Clamp(v, 0, 1); return (byte)Math.Round(255 * (v <= .0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - .055)); }
            return new Color((byte)Math.Round(alpha * 255), B(r), B(g), B(bl));
        }
    }
}
