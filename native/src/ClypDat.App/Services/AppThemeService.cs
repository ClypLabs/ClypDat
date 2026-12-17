using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ClypDat.App.Controls;
using ClypDat.Core.Settings;

namespace ClypDat.App.Services;

/// <summary>
/// One preset, rendered as its own swatch. Every brush here is that preset's
/// colour rather than the active theme's - a dark tile has to stay readable
/// while a light theme is applied, and the other way round.
/// </summary>
public sealed record ThemeOption(
    string Id,
    string Label,
    IBrush AppBackgroundBrush,
    IBrush SurfaceBrush,
    IBrush AccentBrush,
    IBrush LabelTextBrush);

/// <summary>Owns ClypDat's mutable dark-theme resource palette.</summary>
internal static class AppThemeService
{
    private sealed record BackgroundPalette(Application Application, IReadOnlyDictionary<string, Color> Colors);
    private static BackgroundPalette? _backgroundPalette;

    // Every themed colour in the app - the named tokens in Tokens.axaml and the
    // ~210 shades in ThemeRamp.axaml alike - is ClypDat's authored System palette
    // run through one transform. Nothing is hand-picked per theme except the
    // accent, so a shade that has no named token still lands in the right place
    // instead of being flattened onto the nearest one.
    //
    // The dark transforms were fitted against the hand-picked palettes the preset
    // themes originally shipped with; every channel reproduces to within 4/255, so
    // deriving them is not a visible change.
    private enum ColorRole
    {
        // Backgrounds, borders and fills. Re-hued by the dark presets.
        Surface,
        // Text, icons and glyphs. Untouched by the dark presets - text colours
        // stay put for readability - and inverted by the light ones.
        Text,
        // Greens, reds and ambers that carry meaning. Never re-hued; only
        // inverted for light mode, so they stay legible on a pale surface.
        Semantic
    }

    private sealed record ThemeTransform(
        double Hue,
        double SaturationScale, double SaturationBias,
        double LightnessScale, double LightnessBias,
        bool IsLight = false)
    {
        public static readonly ThemeTransform Identity = new(-1, 1, 0, 1, 0);
        public bool IsIdentity => Hue < 0 && !IsLight;
    }

    // Lightness is scaled fully across the range the named tokens occupy (up to
    // ~0.23) and eased back to the source value by 0.40. Without that taper the
    // >1 slope would drag the brightest ramp entries - hairline borders around
    // 0.38 - into mid-greys, which reads as a different design rather than a tint.
    private const double LightnessFullBelow = 0.23;
    private const double LightnessIdentityAbove = 0.40;

    // Light mode inverts lightness, so the ramp's ordering survives: the darkest
    // surface becomes the lightest, the brightest text becomes the darkest.
    //
    // Text and semantic colours are compressed toward the dark end on the way
    // back, because a straight inversion is not enough for them. A muted label at
    // 43% lightness inverts to 57% - still mid-grey, now sitting on a 93% page
    // instead of a 7% one, so it loses most of its contrast. Semantic colours have
    // the same problem: inverted, the caution amber comes back *lighter* than it
    // started. Surfaces need no such help; they are meant to be near the page.
    private const double LightSurfaceSaturationScale = 1.0;
    private const double LightTextLightnessScale = 0.75;
    private const double LightSemanticLightnessScale = 0.85;

    // A custom theme's base used to be painted as picked. A UI ground is not a
    // colour you choose off a spectrum, though - ClypDat's own is #0D1116, and
    // the authored dark family around it sits at S 0.24-0.29 with the page at
    // L 0.069 (#141D24 0.286/0.110, #22303D 0.284/0.186, #2C3B48 0.241/0.227).
    // A mid green off the spectrum is S 0.592 at L 0.404: twice the chroma and
    // six times the lightness of the thing it replaces, painted across every
    // panel in the app.
    //
    // So the pick supplies the hue, and its chroma and lightness are damped
    // towards the band the shipped palette already occupies. A pick inside the
    // band comes back untouched, which is what keeps a custom theme built on
    // #0D1116 rendering byte-for-byte as System. The colour the user chose is
    // still what the swatch and the saved theme show - this is a render step,
    // not an edit of their choice.
    //
    // Damped, not clamped (the light page; the dark one follows the field's
    // own axes, see DarkGround). A hard clamp is what made the picker feel
    // dead: the dark band covered S <= 0.30 and L <= 0.13, so ~87% of the
    // spectrum's travel and 70% of the saturation axis all landed on one single
    // ground per hue, and the only visible event in the whole picker was the
    // dark/light flip. Above
    // the knee the pick is compressed into the headroom below the ceiling on a
    // square-root curve, so movement anywhere on the spectrum moves the app -
    // fastest just past the knee, where most picks sit, and flattening out at
    // the vivid end where the ground would otherwise stop being a ground.
    private const double CustomSurfaceSaturationKnee = 0.30;
    // Chroma is what makes a ground read as the colour that was picked - far
    // more than lightness does, and lightness is the axis that cannot move
    // (a page bright enough to match a pick is a page nothing can be read on).
    // So the saturation ceiling is set high and the page stays dark: the pick's
    // hue arrives at close to full strength on a ground the app can still use.
    private const double CustomSurfaceMaxSaturation = 0.80;

    // The light page: 1 - 0.069 = 0.931 is where the light
    // presets' page lands, and RecolorCustom negates its delta there, so the
    // ramp reproduces stock light from an anchor in this range.
    private const double CustomLightMinLightness = 0.90;
    private const double CustomLightMaxLightness = 0.97;
    private const double CustomLightCeilingLightness = 0.985;
    private const double CustomLightFloorLightness = 0.86;

    // HSL lightness is not brightness. Green carries 71% of relative luminance
    // and blue 7%, so a ground at L 0.19 S 0.80 is luminance 0.086 in green and
    // 0.012 in blue - the same numbers, a page seven times brighter. Left there
    // the picker's hue ring doubles as an unmarked brightness control, and a
    // green page is bright enough that no accent in the blue-violet half can
    // clear a contrast floor against it.
    //
    // So the damped ground is finally fitted by luminance: hue and saturation
    // stay exactly where the pick put them, lightness is searched until the
    // ground lands in the band the shipped pages occupy. #0D1116 is luminance
    // 0.0054 and the light presets' page 0.85, and both sit inside their band,
    // so this is inert for a pick that already reproduces a preset.
    private const double CustomLightMinLuminance = 0.62;
    private const double CustomLightMaxLuminance = 0.92;

    private static readonly IReadOnlyDictionary<string, ThemeTransform> Transforms =
        new Dictionary<string, ThemeTransform>(StringComparer.OrdinalIgnoreCase)
        {
            ["ClypDat Blue"] = new(228.8, 0.4579, 0.1938, 1.5581, -0.0337),
            ["Berry"] = new(266.0, 1.0, 0.6, 1.3914, -0.0269),
            ["Emerald"] = new(161.4, 0.4711, 0.1715, 1.1712, -0.0251),
            ["Rose"] = new(333.2, 0.4942, 0.1639, 1.3705, -0.0263),
            ["Amber"] = new(35.4, 0.7844, 0.1753, 1.3132, -0.0279),

            // Light presets reuse their dark sibling's hue. Scale and bias are
            // unused for them - Recolor inverts lightness outright instead.
            ["Light"] = new(209.0, 1, 0, 1, 0, IsLight: true),
            ["Light Blue"] = new(228.8, 1, 0, 1, 0, IsLight: true),
            ["Light Berry"] = new(265.9, 1, 0, 1, 0, IsLight: true),
            ["Light Emerald"] = new(161.4, 1, 0, 1, 0, IsLight: true),
            ["Light Rose"] = new(333.2, 1, 0, 1, 0, IsLight: true),
            ["Light Amber"] = new(35.4, 1, 0, 1, 0, IsLight: true)
        };

    private static readonly IReadOnlyDictionary<string, Color> PresetAccents =
        new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
        {
            ["System"] = Color.Parse("#5864E8"),
            ["ClypDat Blue"] = Color.Parse("#5864E8"),
            ["Berry"] = Color.Parse("#612da4"),
            ["Emerald"] = Color.Parse("#10B981"),
            ["Rose"] = Color.Parse("#F43F5E"),
            ["Amber"] = Color.Parse("#F59E0B"),

            // Light-mode accents run darker than their dark-mode counterparts: the
            // same indigo that reads as bright on #0D1116 is washed out on a
            // near-white surface.
            ["Light"] = Color.Parse("#4650C9"),
            ["Light Blue"] = Color.Parse("#4650C9"),
            ["Light Berry"] = Color.Parse("#7343E0"),
            ["Light Emerald"] = Color.Parse("#0E9268"),
            ["Light Rose"] = Color.Parse("#D42145"),
            ["Light Amber"] = Color.Parse("#B87608")
        };

    private static readonly string[] LightPresetOrder =
        { "Light", "Light Blue", "Light Berry", "Light Emerald", "Light Rose", "Light Amber" };

    // The System source values for the named tokens, with the role each is
    // recoloured under. System itself is the identity transform, so its rendering
    // is byte-for-byte what the app shipped before themes existed.
    private static readonly (string Key, Color Source, ColorRole Role)[] NamedTokens =
    {
        ("AppBgBrush", Color.Parse("#0D1116"), ColorRole.Surface),
        ("PanelBgBrush", Color.Parse("#101820"), ColorRole.Surface),
        ("SurfaceBrush", Color.Parse("#141D24"), ColorRole.Surface),
        ("SurfaceRaisedBrush", Color.Parse("#1A242E"), ColorRole.Surface),
        ("SurfaceHoverBrush", Color.Parse("#22303D"), ColorRole.Surface),
        ("EdgeBrush", Color.Parse("#232F3A"), ColorRole.Surface),
        ("EdgeStrongBrush", Color.Parse("#2C3B48"), ColorRole.Surface),
        ("DividerBrush", Color.Parse("#1B242D"), ColorRole.Surface),

        ("TextStrongBrush", Color.Parse("#EDF4FB"), ColorRole.Text),
        ("TextBrush", Color.Parse("#D2DEEC"), ColorRole.Text),
        ("TextSubtleBrush", Color.Parse("#9FB2C6"), ColorRole.Text),
        ("TextMutedBrush", Color.Parse("#6B7C8C"), ColorRole.Text),
        ("LabelBrush", Color.Parse("#5C6D7E"), ColorRole.Text),

        ("LinkBrush", Color.Parse("#78B8FF"), ColorRole.Semantic),
        ("CautionBrush", Color.Parse("#E5A00D"), ColorRole.Semantic),
        ("DangerBrush", Color.Parse("#D85E61"), ColorRole.Semantic)
    };

    // ThemeRamp.axaml keys carry their role and their own System hex
    // ("Surface_1D2A36"), so both are recovered from the key on every apply.
    // Recolouring never reads back a previously themed brush, which is what keeps
    // repeated theme switches from compounding.
    private static readonly (string Prefix, ColorRole Role, bool IsColor)[] RampPrefixes =
    {
        ("SurfaceColor_", ColorRole.Surface, true),
        ("TextColor_", ColorRole.Text, true),
        ("SemanticColor_", ColorRole.Semantic, true),
        ("Surface_", ColorRole.Surface, false),
        ("Text_", ColorRole.Text, false),
        ("Semantic_", ColorRole.Semantic, false)
    };

    public static IReadOnlyList<ThemeOption> Options { get; } = new[]
    {
        Option("System"), Option("ClypDat Blue"), Option("Berry"),
        Option("Emerald"), Option("Rose"), Option("Amber")
    };

    public static IReadOnlyList<ThemeOption> LightOptions { get; } =
        LightPresetOrder.Select(Option).ToArray();

    public static bool IsLight(string preset) =>
        Transforms.TryGetValue(Normalize(preset), out var transform) && transform.IsLight;

    public static bool IsLightTheme => _isLightTheme;

    public static string Normalize(string? preset)
    {
        if (string.Equals(preset, "Violet", StringComparison.OrdinalIgnoreCase)) return "Berry";
        if (string.Equals(preset, "Light Violet", StringComparison.OrdinalIgnoreCase)) return "Light Berry";
        return preset is not null && (IsSystem(preset) || Transforms.ContainsKey(preset)) ? preset : "System";
    }

    /// <summary>
    /// The System preset is the only one with no accent of its own - it is ClypDat's
    /// neutral palette following Windows - so it is also the only one the Windows
    /// accent is the natural default for.
    /// </summary>
    public static bool IsSystem(string preset) => string.Equals(preset, "System", StringComparison.OrdinalIgnoreCase);

    /// <summary>The accent a preset uses when the Windows accent colour is switched off.</summary>
    public static Color PresetAccent(string preset) =>
        PresetAccents.TryGetValue(Normalize(preset), out var accent) ? accent : PresetAccents["System"];

    public static void Apply(Application application, string preset, Color systemAccent, bool useSystemAccent,
        CustomThemeSettings? customTheme = null)
    {
        preset = Normalize(preset);
        var transform = Transforms.TryGetValue(preset, out var t) ? t : ThemeTransform.Identity;
        var isCustom = customTheme is not null;
        // Everything downstream reads the ground SurfaceBase returns: the colour
        // the theme is painted in and the colour the accent has to stay legible
        // against are the same colour, and it is this one.
        var (customBase, customLight) = isCustom ? SurfaceBase(Color.Parse(customTheme!.BaseColor), customTheme.BaseSaturation) : (default, false);
        var accent = isCustom ? AdjustAccent(Color.Parse(customTheme!.AccentColor), customBase) : useSystemAccent ? systemAccent : PresetAccent(preset);
        var appBackground = isCustom ? customBase : Recolor(NamedTokens[0].Source, ColorRole.Surface, transform);

        // FluentTheme swaps its whole control-theme resource set on this. Without
        // it every control we have not re-templated - TextBox, ComboBox popups,
        // CheckBox - keeps its dark chrome on a near-white page.
        application.RequestedThemeVariant = isCustom ? (customLight ? ThemeVariant.Light : ThemeVariant.Dark) : transform.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;

        foreach (var (key, source, role) in NamedTokens)
        {
            SetBrush(application, key, isCustom ? RecolorCustom(source, role, customBase, customLight) : Recolor(source, role, transform));
        }
        ApplyRamp(application, transform, isCustom ? customBase : null, customLight);

        SetBrush(application, "AccentBrush", accent);
        SetBrush(application, "AccentBrushHover", (isCustom ? customLight : transform.IsLight)
            ? Blend(accent, appBackground, 0.22)
            : BlendWithWhite(accent, 0.18));
        // A custom ground can be any hue, and mixing an accent into a ground of
        // a different hue mixes towards grey - teal into purple came out a
        // muddy slate that read as neither. Custom tints keep the accent's hue
        // and take only their depth from the ground. The presets' grounds are
        // already in their accent's family, where the plain mix is right.
        Color Tint(double amount) => isCustom ? AccentTint(accent, appBackground, amount) : Blend(accent, appBackground, amount);
        SetBrush(application, "AccentSelectedBrush", Tint(0.78));
        SetBrush(application, "AccentSelectedHoverBrush", Tint(0.84));
        SetBrush(application, "AccentSelectedIconBrush", (isCustom ? customLight : transform.IsLight)
            ? Blend(accent, Colors.Black, 0.25)
            : BlendWithWhite(accent, 0.55));
        SetBrush(application, "AccentGameHoverBrush", Tint(0.84));
        SetBrush(application, "AccentFolderBrush", Tint(0.55));
        SetBrush(application, "AccentHoverBrush", Tint(0.84));

        ApplyFluentAccent(application, accent, appBackground);
        SetBrush(application, "AccentForegroundBrush", BestForeground(accent));
        CaptureBackgroundPalette(application);
        ApplyLogo(application, isCustom ? customLight : transform.IsLight);
    }

    // FluentTheme paints ListBoxItem selection, CheckBox ticks and anything else we
    // have not re-templated from SystemAccentColor and its six shades. Left alone
    // they stay Fluent's stock blue, which shows up as a blue selection box inside
    // an Emerald or Rose window. Color is a struct, so these are re-assigned rather
    // than mutated - the assignment is what notifies the DynamicResource consumers
    // inside Fluent's control themes.
    private static void ApplyFluentAccent(Application application, Color accent, Color appBackground)
    {
        application.Resources["SystemAccentColor"] = accent;
        application.Resources["SystemAccentColorLight1"] = BlendWithWhite(accent, 0.20);
        application.Resources["SystemAccentColorLight2"] = BlendWithWhite(accent, 0.40);
        application.Resources["SystemAccentColorLight3"] = BlendWithWhite(accent, 0.60);
        application.Resources["SystemAccentColorDark1"] = Blend(accent, appBackground, 0.20);
        application.Resources["SystemAccentColorDark2"] = Blend(accent, appBackground, 0.40);
        application.Resources["SystemAccentColorDark3"] = Blend(accent, appBackground, 0.60);
    }

    // The app mark is a near-white shape with a black outline, which disappears
    // against a light page. The light-mode assets are its exact luminance
    // inverse - black shape, white outline - so the two read identically on
    // their own backgrounds. Loaded once each and cached; a theme switch swaps
    // which pair the resources point at, it does not re-decode.
    private static readonly Dictionary<string, Bitmap> LogoCache = new(StringComparer.Ordinal);
    private static bool _isLightTheme;

    /// <summary>Whether the original hexagon mark is in use. Set before the first
    /// theme is applied so the very first paint already carries the right mark.</summary>
    public static bool UseClassicLogo { get; set; }

    private static string LogoPrefix => UseClassicLogo ? "clypdat-classic" : "clypdat-icon";

    /// <summary>The window, taskbar and tray icon for the current mark. Built fresh
    /// for each caller: a WindowIcon becomes a native handle owned by whoever
    /// holds it.</summary>
    public static WindowIcon CreateWindowIcon()
    {
        var copy = new MemoryStream(LoadIconBytes());
        return new WindowIcon(copy);
    }

    public static WindowIcon CreateTrayIcon(bool recording) =>
        recording ? new WindowIcon(new MemoryStream(TrayIconBadge.AddRecordingDot(LoadIconBytes()))) : CreateWindowIcon();

    private static byte[] LoadIconBytes()
    {
        using var asset = AssetLoader.Open(new Uri($"avares://ClypDat/Assets/{(UseClassicLogo ? "clypdat-classic.ico" : "clypdat-icon.ico")}"));
        using var copy = new MemoryStream();
        asset.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Switches every in-app logo in place. The resources are dynamic,
    /// so everything bound to them repaints without being reopened.</summary>
    public static void SetClassicLogo(Application application, bool classic)
    {
        UseClassicLogo = classic;
        ApplyLogo(application, _isLightTheme);
    }

    /// <summary>The app mark for the active theme. Use for surfaces the app paints itself.</summary>
    public static Bitmap CurrentLogo(bool large) => Logo(large, _isLightTheme);

    private static Bitmap Logo(bool large, bool light)
    {
        // Keep every in-app small mark backed by a 32px bitmap. Several compact
        // surfaces draw it at 16–30px, and the old 24px source became soft when
        // About scaled it up.
        var name = $"{LogoPrefix}-{(large ? 256 : 32)}{(light ? "-light" : string.Empty)}.png";
        if (LogoCache.TryGetValue(name, out var cached)) return cached;
        var bitmap = new Bitmap(AssetLoader.Open(new Uri($"avares://ClypDat/Assets/{name}")));
        LogoCache[name] = bitmap;
        return bitmap;
    }

    private static void ApplyLogo(Application application, bool isLight)
    {
        _isLightTheme = isLight;
        application.Resources["AppLogoSmall"] = Logo(false, isLight);
        application.Resources["AppLogoLarge"] = Logo(true, isLight);
    }

    private static void ApplyRamp(Application application, ThemeTransform transform, Color? customBase = null, bool customLight = false)
    {
        // Keys only, then resolve each one back through TryGetResource. A
        // dictionary loaded from XAML can hold its entries as deferred content
        // rather than the finished object, so reading entry.Value directly finds
        // something that is not a brush and skips it - while StaticResource later
        // materializes an instance of its own. That is why the named tokens, which
        // have always gone through TryGetResource, themed correctly at startup
        // while the ramp did not, and why the ramp appeared to fix itself as soon
        // as a theme was picked by hand.
        foreach (var key in RampKeys(application))
        {
            if (!TryMatchRamp(key, out var role, out var isColor, out var source)) continue;

            var themed = customBase is { } baseColor ? RecolorCustom(source, role, baseColor, customLight) : Recolor(source, role, transform);
            if (isColor)
            {
                // Color is a struct, so this shadows the ramp entry with a new
                // value at application level rather than mutating one in place.
                application.Resources[key] = themed;
            }
            else if (TryFindBrush(application.Resources, key, out var brush))
            {
                brush.Color = themed;
            }
        }
    }

    private static IReadOnlyList<string> RampKeys(Application application)
    {
        if (_rampKeys is not null) return _rampKeys;

        var keys = new List<string>();
        foreach (var resources in MergedDictionaries(application.Resources))
        {
            foreach (var entry in resources)
            {
                if (entry.Key is string key && RampPrefixes.Any(p => key.StartsWith(p.Prefix, StringComparison.Ordinal)))
                {
                    keys.Add(key);
                }
            }
        }

        _rampKeys = keys;
        // The ramp is what every non-token surface in the app resolves through,
        // and a silent zero here reads in the UI as "the theme only half applied".
        // Cheap enough to state once per launch.
        AppLog.Info($"Theme ramp: {keys.Count} keys registered.");
        return keys;
    }

    // The ramp is a generated file; its key set cannot change while the app runs.
    private static IReadOnlyList<string>? _rampKeys;

    private static bool TryMatchRamp(string key, out ColorRole role, out bool isColor, out Color source)
    {
        foreach (var (prefix, prefixRole, prefixIsColor) in RampPrefixes)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!TryParseKeyColor(key, prefix, out source)) continue;
            role = prefixRole;
            isColor = prefixIsColor;
            return true;
        }

        role = ColorRole.Surface;
        isColor = false;
        source = default;
        return false;
    }

    // A merged entry declared as <ResourceInclude> is not itself a
    // ResourceDictionary - it is a provider wrapping the loaded one - so a plain
    // type test finds nothing and the ramp silently never gets recoloured.
    private static IEnumerable<ResourceDictionary> MergedDictionaries(IResourceDictionary root)
    {
        foreach (var provider in root.MergedDictionaries)
        {
            foreach (var dictionary in Flatten(provider)) yield return dictionary;
        }
    }

    private static IEnumerable<ResourceDictionary> Flatten(IResourceProvider provider)
    {
        switch (provider)
        {
            case ResourceInclude include when include.Loaded is { } loaded:
                foreach (var dictionary in Flatten(loaded)) yield return dictionary;
                break;
            case ResourceDictionary resources:
                yield return resources;
                foreach (var merged in resources.MergedDictionaries)
                {
                    foreach (var dictionary in Flatten(merged)) yield return dictionary;
                }
                break;
        }
    }

    private static bool TryParseKeyColor(string key, string prefix, out Color color)
    {
        color = default;
        var hex = key[prefix.Length..];
        if (hex.Length is not (6 or 8)) return false;
        try
        {
            color = Color.Parse("#" + hex);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static ThemeOption Option(string id)
    {
        var transform = Transforms.TryGetValue(id, out var t) ? t : ThemeTransform.Identity;
        var text = NamedTokens.First(token => token.Key == "TextBrush");
        return new ThemeOption(
            id, id,
            new ImmutableSolidColorBrush(Recolor(NamedTokens[0].Source, ColorRole.Surface, transform)),
            new ImmutableSolidColorBrush(Recolor(NamedTokens[2].Source, ColorRole.Surface, transform)),
            new ImmutableSolidColorBrush(PresetAccent(id)),
            new ImmutableSolidColorBrush(Recolor(text.Source, ColorRole.Text, transform)));
    }

    /// <summary>
    /// Themed colour lookup for the code-built surfaces that need a Color rather
    /// than a brush - gradient stops, pens built per render. Live wherever the
    /// call is re-evaluated; a value cached in a static field is a snapshot, so
    /// prefer <see cref="Brush"/> where a brush will do.
    /// </summary>
    public static Color ThemeColor(string key, string fallbackHex) =>
        Brush(key, fallbackHex) is ISolidColorBrush brush
            ? brush.Color
            : Color.Parse(fallbackHex);

    /// <summary>
    /// Themed brush lookup for the windows built in code rather than XAML, which
    /// have no StaticResource of their own to resolve. Falls back to the literal
    /// so a missing key degrades to the System colour instead of a blank surface.
    /// </summary>
    public static IBrush Brush(string key, string fallbackHex)
    {
        var application = Application.Current;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            // XAML resource lookup can lazily instantiate a mutable brush on
            // the caller's thread. Workers use only the palette captured by UI.
            var snapshot = Volatile.Read(ref _backgroundPalette);
            var color = snapshot is not null && ReferenceEquals(snapshot.Application, application) && snapshot.Colors.TryGetValue(key, out var saved)
                ? saved : Color.Parse(fallbackHex);
            return new ImmutableSolidColorBrush(color);
        }
        if (application is not null && TryFindBrush(application.Resources, key, out var brush)) return brush;
        // Background-built view models can reach the compositor later. A
        // missing resource must not give them a brush owned by their worker.
        return new ImmutableSolidColorBrush(Color.Parse(fallbackHex));
    }

    private static void CaptureBackgroundPalette(Application application)
    {
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        var keys = NamedTokens.Select(token => token.Key).Concat(RampKeys(application)).Concat(
            ["AccentBrush", "AccentBrushHover", "AccentSelectedBrush", "AccentSelectedHoverBrush", "AccentSelectedIconBrush",
             "AccentGameHoverBrush", "AccentFolderBrush", "AccentHoverBrush", "AccentForegroundBrush"]);
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
            if (TryFindBrush(application.Resources, key, out var brush)) colors[key] = brush.Color;
        Volatile.Write(ref _backgroundPalette, new BackgroundPalette(application, colors));
    }

    // Application.Resources' indexer does not read through merged dictionaries, so
    // a plain lookup would miss Tokens.axaml and SurfaceRamp.axaml entirely.
    // TryGetResource does traverse them, which is what lets the tokens live in
    // their own files instead of being duplicated into App.axaml to be reachable.
    private static void SetBrush(Application application, string key, Color color)
    {
        if (TryFindBrush(application.Resources, key, out var brush)) brush.Color = color;
    }

    private static bool TryFindBrush(IResourceDictionary resources, string key, out SolidColorBrush brush)
    {
        if (resources.TryGetResource(key, null, out var value) && value is SolidColorBrush found)
        {
            brush = found;
            return true;
        }

        brush = null!;
        return false;
    }

    private static Color Recolor(Color source, ColorRole role, ThemeTransform transform)
    {
        if (transform.IsIdentity) return source;

        var (hue, saturation, lightness) = ToHsl(source);

        if (transform.IsLight)
        {
            // Inverting lightness is what makes a light theme out of a palette
            // authored dark: the ordering survives, so a raised surface stays
            // distinguishable from the page and strong text stays strongest.
            var invertedLightness = 1 - lightness;
            return role switch
            {
                ColorRole.Surface => FromHsl(
                    transform.Hue,
                    Clamp(saturation * LightSurfaceSaturationScale),
                    invertedLightness,
                    source.A),
                // Text and semantic colours keep their own hue. Re-hueing text
                // would tint the whole page; re-hueing a red would stop it
                // meaning "danger".
                ColorRole.Text => FromHsl(
                    hue, saturation, invertedLightness * LightTextLightnessScale, source.A),
                _ => FromHsl(
                    hue, saturation, invertedLightness * LightSemanticLightnessScale, source.A)
            };
        }

        // The dark presets tint surfaces only. Text stays as authored, and a
        // semantic green has to stay green to still say what it says.
        if (role != ColorRole.Surface) return source;

        var themedSaturation = Clamp(saturation * transform.SaturationScale + transform.SaturationBias);
        var scaled = Clamp(lightness * transform.LightnessScale + transform.LightnessBias);
        var weight = LightnessWeight(lightness);
        var themedLightness = lightness + (scaled - lightness) * weight;
        return FromHsl(transform.Hue, themedSaturation, themedLightness, source.A);
    }

    /// <summary>
    /// The ground a custom theme is painted in, and whether it is a light one.
    /// A colour off the field is a colour, not a UI background, so the pick
    /// supplies the hue and its chroma and lightness are compressed into the band
    /// ClypDat's own palette occupies (DarkGround, LightGround): a vivid magenta
    /// becomes a deep plum page, not a neon one and not a mid-tone one.
    ///
    /// Dark or light follows the pick, not a switch: pale picks - the field's
    /// top-left corner, up to white - paint the light band. Between the two the
    /// ground is mixed from both over a short stretch of pick lightness, so
    /// dragging towards white turns the app light smoothly instead of with a
    /// jump, and mid-tone grounds exist only inside that stretch.
    ///
    /// `saturation` is the theme's saturation slider: the share of the
    /// ground's colour kept, applied last so it washes out whatever the pick
    /// painted without moving its brightness.
    /// </summary>
    private static (Color Ground, bool Light) SurfaceBase(Color picked, double saturation = 1)
    {
        var (_, _, lightness) = ToHsl(picked);
        var t = Math.Clamp((lightness - LightGroundFrom) / (LightGroundTo - LightGroundFrom), 0, 1);
        t = t * t * (3 - 2 * t);
        var ground = t <= 0 ? DarkGround(picked)
            : t >= 1 ? LightGround(picked)
            : Blend(DarkGround(picked), LightGround(picked), t);
        ground = Desaturate(ground, saturation);
        return (ground, CustomLight(ground));
    }

    // Scales HSL saturation and refits lightness so luminance - how bright the
    // page reads - stays where it was.
    private static Color Desaturate(Color ground, double amount)
    {
        amount = double.IsFinite(amount) ? Math.Clamp(amount, 0, 1) : 1;
        if (amount >= 1) return ground;
        var (hue, saturation, lightness) = ToHsl(ground);
        var luminance = RelativeLuminance(ground);
        return FitLuminance(hue, saturation * amount, lightness, ground.A, luminance, luminance);
    }

    // HSL lightness of the pick across which the ground crosses from the dark
    // band to the light one. A pure hue is 0.5, so every vivid pick stays dark.
    private const double LightGroundFrom = 0.74, LightGroundTo = 0.88;

    // The dark page. Both of its axes follow the field's, so every move of the
    // thumb moves the app. Damping HSL saturation and clamping luminance did
    // not: along the field's top edge every colour is HSL saturation 1 and far
    // brighter than a page may be, so the whole bright half landed on one
    // ground per hue and dragging across it changed nothing.
    //
    // Chroma comes from how far across the field the pick is (HSV saturation),
    // scaled to the ceiling, and never more than the pick's own: muted picks,
    // and ClypDat's own #0D1116, keep theirs. Brightness is the pick's
    // perceived lightness, kept as is up to the knee and compressed above it
    // into the headroom below the ceiling - linearly, so it keeps moving all
    // the way to the top of the field rather than flattening out.
    private static Color DarkGround(Color picked)
    {
        var (hue, saturation, lightness) = ToHsl(picked);
        var (_, fieldSaturation, _) = ToHsv(picked);
        var groundSaturation = Math.Min(saturation, fieldSaturation * CustomSurfaceMaxSaturation);
        var pickLightness = CieLightness(RelativeLuminance(picked));
        if (pickLightness <= DarkGroundKneeLightness && groundSaturation >= saturation) return picked;
        var groundLightness = pickLightness <= DarkGroundKneeLightness
            ? pickLightness
            : DarkGroundKneeLightness + (DarkGroundMaxLightness - DarkGroundKneeLightness)
                * (pickLightness - DarkGroundKneeLightness) / (100 - DarkGroundKneeLightness);
        var target = CieLuminance(groundLightness);
        return FitLuminance(hue, groundSaturation, lightness, picked.A, target, target);
    }

    // CIE L*: up to 10 (#0D1116 is 4.9) a pick is already a page; 24 is the
    // brightest a page gets, around the authored family's brightest panel, so
    // the derived surfaces stay inside the range the ramp was fitted against.
    private const double DarkGroundKneeLightness = 10, DarkGroundMaxLightness = 24;

    private static Color LightGround(Color picked)
    {
        var (hue, saturation, lightness) = ToHsl(picked);
        return FitLuminance(
            hue,
            Damp(saturation, 0, CustomSurfaceSaturationKnee, 0, CustomSurfaceMaxSaturation),
            Damp(lightness, CustomLightMinLightness, CustomLightMaxLightness,
                CustomLightFloorLightness, CustomLightCeilingLightness),
            picked.A,
            CustomLightMinLuminance,
            CustomLightMaxLuminance);
    }

    private static double CieLightness(double luminance) =>
        luminance > 216d / 24389 ? 116 * Math.Cbrt(luminance) - 16 : luminance * 24389d / 27;

    private static double CieLuminance(double lightness) =>
        lightness > 8 ? Math.Pow((lightness + 16) / 116, 3) : lightness * 27d / 24389;

    /// <summary>The accent a custom theme paints, lifted or deepened until it reads on its ground.</summary>
    public static Color CustomAccent(Color accent, Color ground) => AdjustAccent(accent, ground);

    /// <summary>The colour a custom theme with this base is painted in.</summary>
    public static Color CustomGround(Color picked, double saturation = 1) => SurfaceBase(picked, saturation).Ground;

    /// <summary>True when black text reads better than white on this ground.</summary>
    public static bool CustomLight(Color ground) => Contrast(Colors.Black, ground) > Contrast(Colors.White, ground);

    /// <summary>
    /// The window, panel, card and raised surfaces a custom theme on this ground
    /// paints, as Apply paints them.
    /// </summary>
    public static IReadOnlyList<Color> CustomSurfaces(Color ground, bool light) =>
        NamedTokens.Take(4).Select(token => RecolorCustom(token.Source, token.Role, ground, light)).ToArray();

    // Luminance rises monotonically with lightness at a fixed hue and
    // saturation, so a bisection on lightness lands on the band edge without
    // touching the two channels that carry the pick's identity.
    private static Color FitLuminance(double hue, double saturation, double lightness, byte alpha,
        double minimum, double maximum)
    {
        var ground = FromHsl(hue, saturation, lightness, alpha);
        var luminance = RelativeLuminance(ground);
        if (luminance >= minimum && luminance <= maximum) return ground;

        var target = luminance > maximum ? maximum : minimum;
        var (low, high) = luminance > maximum ? (0d, lightness) : (lightness, 1d);
        for (var step = 0; step < 24; step++)
        {
            var middle = (low + high) / 2;
            if (RelativeLuminance(FromHsl(hue, saturation, middle, alpha)) > target) high = middle;
            else low = middle;
        }
        return FromHsl(hue, saturation, (low + high) / 2, alpha);
    }

    // Identity inside [kneeLow, kneeHigh]; outside it the remaining travel is
    // folded into [floor, kneeLow] and [kneeHigh, ceiling]. Monotonic and
    // continuous at both knees, so dragging the spectrum never stalls and never
    // jumps. The square root is what puts the response where the picks are: a
    // linear fold spends the same output range on the last 40% of the axis as
    // on the first 10% past the knee, and reads as no response at all.
    private static double Damp(double value, double kneeLow, double kneeHigh, double floor, double ceiling)
    {
        if (value <= kneeLow)
            return kneeLow <= 0 ? kneeLow : floor + Math.Sqrt(Math.Max(value, 0) / kneeLow) * (kneeLow - floor);
        if (value <= kneeHigh) return value;
        return kneeHigh >= 1 ? kneeHigh : kneeHigh + Math.Sqrt((Math.Min(value, 1) - kneeHigh) / (1 - kneeHigh)) * (ceiling - kneeHigh);
    }

    private static Color RecolorCustom(Color source, ColorRole role, Color baseColor, bool light)
    {
        // Text and semantic colours follow the same rule the presets do:
        // untouched on a dark ground, inverted on a light one. Deriving them
        // from the base instead is what made "New theme" repaint the whole
        // window before the user had touched anything - roughly a hundred keys
        // that Recolor returns byte-for-byte were being rewritten.
        //
        // Two ways it went wrong, both from asking a question about text of
        // things that are not text. Every Text token above lightness .66 blended
        // all the way to pure white, throwing the authored colour away. And
        // EnsureContrast - "can this be read against the page" - was applied to
        // coloured *fills*: the recording button's #3A1E24 background is meant
        // to sit close to the page, so forcing it to 3:1 against the page raised
        // its luminance fourfold and turned it pink.
        //
        // A custom ground is the pick itself, so it can sit anywhere between
        // black and white, and on a mid-tone ground the authored text no longer
        // reads. Text alone - not fills - gets a contrast floor: as much as it
        // had on the stock page, capped at AA, reached by moving it towards
        // white or black and no further than needed.
        if (role != ColorRole.Surface)
        {
            var themed = source;
            if (light)
            {
                var (textHue, textSaturation, textLightness) = ToHsl(source);
                var scale = role == ColorRole.Text ? LightTextLightnessScale : LightSemanticLightnessScale;
                themed = FromHsl(textHue, textSaturation, (1 - textLightness) * scale, source.A);
            }
            return role == ColorRole.Text
                ? EnsureTextContrast(themed, baseColor, Math.Min(TextContrastFloor, Contrast(source, NamedTokens[0].Source)), light)
                : themed;
        }

        var (hue, saturation, baseLightness) = ToHsl(baseColor);
        var (_, _, sourceLightness) = ToHsl(source);
        var (_, _, appLightness) = ToHsl(NamedTokens[0].Source);
        var delta = sourceLightness - appLightness;
        var target = Clamp(baseLightness + (light ? -delta : delta));
        // The page carries the pick's chroma; the panels stacked on top of it
        // give some back. Held at full saturation a vivid pick turns every card,
        // row and popover into the same neon block and the depth cue the ramp
        // exists for - each surface a step further from the page - stops
        // reading. The falloff is on distance from the page in either
        // direction, so the page itself is untouched.
        var lift = Math.Abs(target - baseLightness);
        return FromHsl(hue, saturation / (1 + SurfaceSaturationFalloff * lift), target, source.A);
    }

    private const double SurfaceSaturationFalloff = 2.5;
    private const double TextContrastFloor = 4.5;

    // Moves text along its own lightness, towards black on a light ground and
    // white on a dark one, only as far as `required` asks.
    private static Color EnsureTextContrast(Color text, Color ground, double required, bool light)
    {
        if (Contrast(text, ground) >= required) return text;
        var (hue, saturation, lightness) = ToHsl(text);
        double near = lightness, far = light ? 0 : 1;
        if (Contrast(FromHsl(hue, saturation, far, text.A), ground) < required) return FromHsl(hue, saturation, far, text.A);
        for (var step = 0; step < 20; step++)
        {
            var middle = (near + far) / 2;
            if (Contrast(FromHsl(hue, saturation, middle, text.A), ground) >= required) far = middle;
            else near = middle;
        }
        return FromHsl(hue, saturation, far, text.A);
    }

    // Preferred floor, and the floor that is actually enforced. A fill wants 3:1
    // against the page, but some hues cannot reach it and stay themselves:
    // #7A00FF, a violet at full strength, is 2.96 against pure black, because
    // its blue primary is 7% of the luminance. Draining its chroma to buy the
    // last 0.04 is what turned a deep violet pick into pale lavender. So the
    // accent is lifted towards 3, kept at full chroma if it gets past 2, and
    // only desaturated when even a fully bright version misses that.
    private const double AccentPreferredContrast = 3;
    private const double AccentMinimumContrast = 2;

    // An accent has to be legible against the page, and a pick can arrive too
    // close to it to be - #490098 on any dark ground, say. The lift used to run
    // on HSL lightness, which is the wrong axis: past L 0.5 raising it is
    // literally mixing in white, so a deep violet came back as pale lavender
    // and did not read as the colour that was picked at all.
    //
    // Value first instead. Raising HSV value leaves hue and saturation exactly
    // where they were - #490098 becomes #7A00FF, the same violet at full
    // strength - and only when the fully bright version still misses the floor
    // is chroma spent, which is the case for the blue-violet end whose primary
    // carries 7% of the luminance. So the accent gives up saturation only when
    // there is nothing else left to give.
    private static Color AdjustAccent(Color accent, Color background)
    {
        if (Contrast(accent, background) >= AccentPreferredContrast) return accent;
        var (hue, saturation, value) = ToHsv(accent);
        var up = Contrast(Colors.White, background) >= Contrast(Colors.Black, background);

        var lifted = accent;
        for (var step = 1; step <= 100; step++)
        {
            lifted = FromHsv(hue, saturation, Clamp(value + (up ? step : -step) / 100d), accent.A);
            if (Contrast(lifted, background) >= AccentPreferredContrast) return lifted;
        }

        if (Contrast(lifted, background) >= AccentMinimumContrast) return lifted;

        for (var step = 1; step <= 100; step++)
        {
            var candidate = FromHsv(hue, Clamp(saturation * (1 - step / 100d)), up ? 1 : 0, accent.A);
            if (Contrast(candidate, background) >= AccentMinimumContrast) return candidate;
        }

        return up ? Colors.White : Colors.Black;
    }

    private static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta < 1e-9) return (0, 0, max);

        double hue;
        if (Math.Abs(max - r) < 1e-9) hue = (g - b) / delta + (g < b ? 6 : 0);
        else if (Math.Abs(max - g) < 1e-9) hue = (b - r) / delta + 2;
        else hue = (r - g) / delta + 4;
        return (hue * 60, max <= 0 ? 0 : delta / max, max);
    }

    private static Color FromHsv(double hue, double saturation, double value, byte alpha)
    {
        var lightness = value * (1 - saturation / 2);
        var hslSaturation = lightness is <= 0 or >= 1
            ? 0
            : (value - lightness) / Math.Min(lightness, 1 - lightness);
        return FromHsl(hue, hslSaturation, lightness, alpha);
    }

    // The accent's hue and most of its chroma, at the lightness the plain mix
    // `amount` of the way from the accent to the ground would have.
    private static Color AccentTint(Color accent, Color ground, double amount)
    {
        var (hue, saturation, _) = ToHsl(accent);
        var (_, _, lightness) = ToHsl(Blend(accent, ground, amount));
        return FromHsl(hue, saturation * AccentTintSaturation, lightness, accent.A);
    }

    private const double AccentTintSaturation = 0.65;

    // White unless the fill is close to white. Neither contrast nor brightness
    // says that: the WCAG ratio flips to black at luminance 0.18, and a bright
    // mint like #00F5A0 is luminance 0.68 while being nowhere near white.
    // Whiteness is - the share of white mixed into the colour, its smallest
    // channel (HWB). A vivid colour has none, however bright; a pastel or
    // off-white is mostly white, and only those get black text, the way
    // Discord's buttons stay white on every vivid accent.
    private static Color BestForeground(Color background)
    {
        var whiteness = Math.Min(background.R, Math.Min(background.G, background.B)) / 255d;
        return whiteness >= AccentForegroundBlackWhiteness && RelativeLuminance(background) > 0.5 ? Colors.Black : Colors.White;
    }

    private const double AccentForegroundBlackWhiteness = 0.6;

    /// <summary>The text colour drawn on an accent fill.</summary>
    public static Color AccentForeground(Color accent) => BestForeground(accent);

    /// <summary>The WCAG contrast ratio between two colours, 1 to 21.</summary>
    public static double ContrastRatio(Color first, Color second) => Contrast(first, second);

    private static double Contrast(Color first, Color second)
    {
        // Each luminance once: the accent field runs this for every pixel.
        var a = RelativeLuminance(first);
        var b = RelativeLuminance(second);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }

    private static double LightnessWeight(double lightness)
    {
        if (lightness <= LightnessFullBelow) return 1;
        if (lightness >= LightnessIdentityAbove) return 0;
        return (LightnessIdentityAbove - lightness) / (LightnessIdentityAbove - LightnessFullBelow);
    }

    private static (double Hue, double Saturation, double Lightness) ToHsl(Color color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var lightness = (max + min) / 2;
        if (Math.Abs(max - min) < 1e-9) return (0, 0, lightness);

        var delta = max - min;
        var saturation = lightness > 0.5 ? delta / (2 - max - min) : delta / (max + min);
        double hue;
        if (Math.Abs(max - r) < 1e-9) hue = (g - b) / delta + (g < b ? 6 : 0);
        else if (Math.Abs(max - g) < 1e-9) hue = (b - r) / delta + 2;
        else hue = (r - g) / delta + 4;
        return (hue * 60, saturation, lightness);
    }

    private static Color FromHsl(double hue, double saturation, double lightness, byte alpha)
    {
        if (saturation <= 0)
        {
            var grey = (byte)Math.Round(Clamp(lightness) * 255);
            return Color.FromArgb(alpha, grey, grey, grey);
        }

        var q = lightness < 0.5 ? lightness * (1 + saturation) : lightness + saturation - lightness * saturation;
        var p = 2 * lightness - q;
        var h = hue / 360.0;
        return Color.FromArgb(
            alpha,
            Channel(p, q, h + 1.0 / 3),
            Channel(p, q, h),
            Channel(p, q, h - 1.0 / 3));
    }

    private static byte Channel(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        double value;
        if (t < 1.0 / 6) value = p + (q - p) * 6 * t;
        else if (t < 1.0 / 2) value = q;
        else if (t < 2.0 / 3) value = p + (q - p) * (2.0 / 3 - t) * 6;
        else value = p;
        return (byte)Math.Round(Clamp(value) * 255);
    }

    private static double Clamp(double value) => value < 0 ? 0 : value > 1 ? 1 : value;

    private static Color BlendWithWhite(Color color, double amount) => Blend(color, Colors.White, amount);
    private static Color Blend(Color from, Color to, double amount) => Color.FromArgb(
        (byte)(from.A + (to.A - from.A) * amount),
        (byte)(from.R + (to.R - from.R) * amount),
        (byte)(from.G + (to.G - from.G) * amount),
        (byte)(from.B + (to.B - from.B) * amount));
}
