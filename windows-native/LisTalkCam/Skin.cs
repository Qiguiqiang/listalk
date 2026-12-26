using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace LisTalkCam;

/// <summary>
/// The colours of the app: dark or light, and one theme colour. Each follows Windows or the choice
/// made in Settings. Tokens.axaml holds one brush per token; they are recoloured here in place, so
/// everything painted with them changes at once, without reloading a window.
/// Skin.kt does the same on the phone; keep the two in step.
/// </summary>
public static class Skin
{
    public const string Green = "#2CE8A5";
    /// <summary>Offered next to "follow Windows" and a colour of one's own.</summary>
    public static readonly string[] Presets = { Green, "#29C5F6", "#4C8DFF", "#9B7BFF", "#FF6FAE", "#FF9A3D" };

    private static readonly (string Key, string Dark, string Light)[] Plain =
    {
        ("Bg", "#0B0E13", "#F4F6F9"),
        ("BgTop", "#0E131A", "#FBFCFD"),
        ("SidebarBg", "#0D1118", "#ECEFF4"),
        ("HeaderBg", "#73151B24", "#B3FFFFFF"),
        ("Surface", "#151B24", "#FFFFFF"),
        ("SurfaceHi", "#1C2531", "#E4E9F0"),
        ("SurfaceIn", "#0F141C", "#EFF2F6"),
        ("Stroke", "#26303F", "#DCE2EA"),
        ("StrokeHi", "#334155", "#C1CAD6"),
        ("Divider", "#8C26303F", "#E8ECF2"),
        ("Hover", "#1E2836", "#DDE3EB"),
        ("Text1", "#F2F5F9", "#161C25"),
        ("Text2", "#9AA7B8", "#4B5768"),
        ("Text3", "#5F6D80", "#6B7787"),
        ("SegOff", "#232E3F", "#DCE2EA"),
        ("TrackOff", "#2A3648", "#C4CDD9"),
        ("KnobOff", "#8B98AB", "#FFFFFF"),
        ("MenuBg", "#1A2230", "#FFFFFF"),
        ("ModalBg", "#141A24", "#FFFFFF"),
        ("Scrim", "#A804060A", "#73141A22"),
        ("ErrorDim", "#3A1D22", "#FCE9E9"),
        ("ErrorHover", "#46232A", "#F8D9D9"),
    };

    private static AppSettings? _settings;
    /// <summary>After a change, for controls that draw themselves.</summary>
    public static event Action? Changed;

    public static void Start(AppSettings settings)
    {
        if (_settings is null && Application.Current?.PlatformSettings is { } windows)
            windows.ColorValuesChanged += (_, _) => Dispatcher.UIThread.Post(Apply);
        _settings = settings;
        Apply();
    }

    /// <summary>The accent colour set in Windows.</summary>
    public static Color SystemAccent => Application.Current?.PlatformSettings?.GetColorValues().AccentColor1 ?? Color.Parse(Green);

    public static void Apply()
    {
        if (_settings is not { } s || Application.Current is not { } app) return;
        bool dark = s.Appearance switch
        {
            "dark" => true,
            "light" => false,
            _ => app.PlatformSettings?.GetColorValues().ThemeVariant != PlatformThemeVariant.Light,
        };
        foreach (var (key, d, l) in Plain) Set(key, Color.Parse(dark ? d : l));

        var surface = Tokens.C("Surface");
        var chosen = s.AccentColor == "system" ? SystemAccent : Color.TryParse(s.AccentColor, out var own) ? own : Color.Parse(Green);
        // Areas stay close to the colour that was picked; letters and icons need more contrast.
        var accent = Fit(chosen, surface, 3);
        var end = Tokens.Mix(accent, Colors.Black, dark ? .22 : .12);
        Set("Accent", accent);
        Set("AccentText", Fit(chosen, surface, 4.8));
        Set("AccentEnd", end);
        Set("AccentDim", Tokens.Mix(surface, accent, dark ? .17 : .12));
        Set("AccentBorder", Veil(accent));
        Set("OnAccent", Contrast(Colors.White, accent) > 3.1 ? Colors.White : Tokens.Mix(accent, Colors.Black, .88));
        // The speaker channel stays blue, unless that is what the theme colour is.
        var second = Color.Parse(HueGap(accent, Color.Parse("#45C7F2")) < 35 ? "#A98BFF" : "#45C7F2");
        var sky = Fit(second, surface, 3);
        Set("Sky", sky);
        Set("SkyText", Fit(second, surface, 4.8));
        Set("SkyDim", Tokens.Mix(surface, sky, dark ? .17 : .12));
        var warn = Fit(Color.Parse("#FFB224"), surface, 4.8);
        Set("Warn", warn);
        Set("WarnDim", Color.Parse(dark ? "#1FFFB224" : "#33FFB224"));
        Set("WarnBorder", Veil(warn));
        var error = Fit(Color.Parse("#FF5C5C"), surface, 4.8);
        Set("Error", error);
        Set("ErrorBorder", Veil(error));
        Blend("AccentGradient", accent, end);
        Blend("ProgGradient", accent, end);
        Blend("HeroGradient", dark ? Tokens.C("SurfaceHi") : surface, dark ? surface : Color.Parse("#F1F5FA"));

        // Text selection, scroll bars and the like come from Fluent and use these.
        app.Resources["SystemAccentColor"] = accent;
        for (int i = 1; i <= 3; i++)
        {
            app.Resources[$"SystemAccentColorLight{i}"] = Tokens.Mix(accent, Colors.White, i * .15);
            app.Resources[$"SystemAccentColorDark{i}"] = Tokens.Mix(accent, Colors.Black, i * .15);
        }
        app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Changed?.Invoke();
    }

    private static void Set(string key, Color c) { if (Tokens.B(key) is SolidColorBrush b) b.Color = c; }
    private static void Blend(string key, Color a, Color b)
    {
        if (Tokens.B(key) is GradientBrush g) g.GradientStops = new GradientStops { new(a, 0), new(b, 1) };
    }
    private static Color Veil(Color c) => Color.FromArgb(0x59, c.R, c.G, c.B);

    private static double Luminance(Color c)
    {
        static double Lin(byte v) { double x = v / 255.0; return x <= .03928 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4); }
        return .2126 * Lin(c.R) + .7152 * Lin(c.G) + .0722 * Lin(c.B);
    }
    /// <summary>WCAG contrast ratio, 1 to 21.</summary>
    public static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }
    /// <summary>Any colour can be picked, so it is moved towards white or black until it stands out enough here.</summary>
    private static Color Fit(Color c, Color background, double ratio)
    {
        var to = Luminance(background) < .18 ? Colors.White : Colors.Black;
        for (double t = 0; t < 1; t += .04)
            if (Tokens.Mix(c, to, t) is var m && Contrast(m, background) >= ratio) return m;
        return to;
    }
    private static double HueGap(Color a, Color b)
    {
        var (x, y) = (a.ToHsv(), b.ToHsv());
        double d = Math.Abs(x.H - y.H);
        return x.S < .2 ? 360 : Math.Min(d, 360 - d);
    }
}
