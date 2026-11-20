using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using TERMinator.Windows.Models;

namespace TERMinator.Windows.Effects;

/// <summary>
/// CRT / scanline post-process applied to the terminal canvas.
///
/// Every property maps to a constant register in Shaders/CrtEffect.ps, so
/// changing one updates the picture on the next frame — the options dialog
/// drives these live while a session is connected.
/// </summary>
public sealed class CrtShaderEffect : ShaderEffect
{
    private static readonly PixelShader Shader = new()
    {
        UriSource = new Uri("pack://application:,,,/TERMinator;component/Shaders/CrtEffect.ps")
    };

    /// <summary>
    /// ps_3_0 has no software fallback. Where the GPU can't run it we leave the
    /// terminal unfiltered rather than showing a blank surface.
    /// </summary>
    public static bool IsSupported =>
        System.Windows.Media.RenderCapability.IsPixelShaderVersionSupported(3, 0);

    public CrtShaderEffect()
    {
        PixelShader = Shader;

        UpdateShaderValue(InputProperty);
        UpdateShaderValue(CurvatureProperty);
        UpdateShaderValue(ScanlineIntensityProperty);
        UpdateShaderValue(ScanlineCountProperty);
        UpdateShaderValue(MaskIntensityProperty);
        UpdateShaderValue(MaskPitchProperty);
        UpdateShaderValue(GlowProperty);
        UpdateShaderValue(VignetteProperty);
        UpdateShaderValue(BrightnessProperty);
        UpdateShaderValue(AberrationProperty);
        UpdateShaderValue(FlickerProperty);
        UpdateShaderValue(TimeProperty);
        UpdateShaderValue(TexelSizeProperty);
        UpdateShaderValue(TintProperty);
        UpdateShaderValue(TintAmountProperty);
        UpdateShaderValue(OutputSizeProperty);
        UpdateShaderValue(OverscanProperty);
        UpdateShaderValue(BloomThresholdProperty);
        UpdateShaderValue(BeamWidthProperty);
        UpdateShaderValue(InterlaceProperty);
        UpdateShaderValue(VerticalHoldProperty);
        UpdateShaderValue(NoiseProperty);
        UpdateShaderValue(ScanSweepProperty);
        UpdateShaderValue(PictureRectProperty);
    }

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty("Input", typeof(CrtShaderEffect), 0);

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    private static DependencyProperty Scalar(string name, int register, double def) =>
        DependencyProperty.Register(name, typeof(double), typeof(CrtShaderEffect),
            new UIPropertyMetadata(def, PixelShaderConstantCallback(register)));

    public static readonly DependencyProperty CurvatureProperty = Scalar("Curvature", 0, 0.0);
    public static readonly DependencyProperty ScanlineIntensityProperty = Scalar("ScanlineIntensity", 1, 0.35);
    public static readonly DependencyProperty ScanlineCountProperty = Scalar("ScanlineCount", 2, 240.0);
    public static readonly DependencyProperty MaskIntensityProperty = Scalar("MaskIntensity", 3, 0.0);
    public static readonly DependencyProperty MaskPitchProperty = Scalar("MaskPitch", 4, 3.0);
    public static readonly DependencyProperty GlowProperty = Scalar("Glow", 5, 0.25);
    public static readonly DependencyProperty VignetteProperty = Scalar("Vignette", 6, 0.15);
    public static readonly DependencyProperty BrightnessProperty = Scalar("Brightness", 7, 1.15);
    public static readonly DependencyProperty AberrationProperty = Scalar("Aberration", 8, 0.0);
    public static readonly DependencyProperty FlickerProperty = Scalar("Flicker", 9, 0.0);
    public static readonly DependencyProperty TimeProperty = Scalar("Time", 10, 0.0);
    public static readonly DependencyProperty TintAmountProperty = Scalar("TintAmount", 13, 0.0);
    public static readonly DependencyProperty OverscanProperty = Scalar("Overscan", 15, 0.0);
    public static readonly DependencyProperty BloomThresholdProperty = Scalar("BloomThreshold", 16, 0.35);
    public static readonly DependencyProperty BeamWidthProperty = Scalar("BeamWidth", 17, 1.0);
    public static readonly DependencyProperty InterlaceProperty = Scalar("Interlace", 18, 0.0);
    public static readonly DependencyProperty VerticalHoldProperty = Scalar("VerticalHold", 19, 0.0);
    public static readonly DependencyProperty NoiseProperty = Scalar("Noise", 20, 0.0);
    public static readonly DependencyProperty ScanSweepProperty = Scalar("ScanSweep", 21, 0.0);

    public static readonly DependencyProperty TexelSizeProperty =
        DependencyProperty.Register(nameof(TexelSize), typeof(Size), typeof(CrtShaderEffect),
            new UIPropertyMetadata(new Size(1.0 / 640, 1.0 / 400), PixelShaderConstantCallback(11)));

    public static readonly DependencyProperty TintProperty =
        DependencyProperty.Register(nameof(Tint), typeof(Color), typeof(CrtShaderEffect),
            new UIPropertyMetadata(Colors.White, PixelShaderConstantCallback(12)));

    public static readonly DependencyProperty OutputSizeProperty =
        DependencyProperty.Register(nameof(OutputSize), typeof(Size), typeof(CrtShaderEffect),
            new UIPropertyMetadata(new Size(1280, 800), PixelShaderConstantCallback(14)));

    /// <summary>
    /// The picture inside the element as (x, y, width, height) fractions of the element. The tube is drawn over
    /// this rect only; outside it the input passes through untouched (the terminal's black letterbox bands).
    /// Default (0, 0, 1, 1) is the whole element, which is what the thumbnails and overlays use.
    /// </summary>
    public static readonly DependencyProperty PictureRectProperty =
        DependencyProperty.Register(nameof(PictureRect), typeof(Point4D), typeof(CrtShaderEffect),
            new UIPropertyMetadata(new Point4D(0, 0, 1, 1), PixelShaderConstantCallback(22)));

    public Point4D PictureRect { get => (Point4D)GetValue(PictureRectProperty); set => SetValue(PictureRectProperty, value); }

    public double Curvature { get => (double)GetValue(CurvatureProperty); set => SetValue(CurvatureProperty, value); }
    public double ScanlineIntensity { get => (double)GetValue(ScanlineIntensityProperty); set => SetValue(ScanlineIntensityProperty, value); }
    public double ScanlineCount { get => (double)GetValue(ScanlineCountProperty); set => SetValue(ScanlineCountProperty, value); }
    public double MaskIntensity { get => (double)GetValue(MaskIntensityProperty); set => SetValue(MaskIntensityProperty, value); }
    public double MaskPitch { get => (double)GetValue(MaskPitchProperty); set => SetValue(MaskPitchProperty, value); }
    public double Glow { get => (double)GetValue(GlowProperty); set => SetValue(GlowProperty, value); }
    public double Vignette { get => (double)GetValue(VignetteProperty); set => SetValue(VignetteProperty, value); }
    public double Brightness { get => (double)GetValue(BrightnessProperty); set => SetValue(BrightnessProperty, value); }
    public double Aberration { get => (double)GetValue(AberrationProperty); set => SetValue(AberrationProperty, value); }
    public double Flicker { get => (double)GetValue(FlickerProperty); set => SetValue(FlickerProperty, value); }
    public double Time { get => (double)GetValue(TimeProperty); set => SetValue(TimeProperty, value); }
    public double TintAmount { get => (double)GetValue(TintAmountProperty); set => SetValue(TintAmountProperty, value); }
    public Size TexelSize { get => (Size)GetValue(TexelSizeProperty); set => SetValue(TexelSizeProperty, value); }
    public Color Tint { get => (Color)GetValue(TintProperty); set => SetValue(TintProperty, value); }
    public Size OutputSize { get => (Size)GetValue(OutputSizeProperty); set => SetValue(OutputSizeProperty, value); }
    public double Overscan { get => (double)GetValue(OverscanProperty); set => SetValue(OverscanProperty, value); }
    public double BloomThreshold { get => (double)GetValue(BloomThresholdProperty); set => SetValue(BloomThresholdProperty, value); }
    public double BeamWidth { get => (double)GetValue(BeamWidthProperty); set => SetValue(BeamWidthProperty, value); }
    public double Interlace { get => (double)GetValue(InterlaceProperty); set => SetValue(InterlaceProperty, value); }
    public double VerticalHold { get => (double)GetValue(VerticalHoldProperty); set => SetValue(VerticalHoldProperty, value); }
    public double Noise { get => (double)GetValue(NoiseProperty); set => SetValue(NoiseProperty, value); }
    public double ScanSweep { get => (double)GetValue(ScanSweepProperty); set => SetValue(ScanSweepProperty, value); }

    /// <summary>
    /// Copies every tunable from <paramref name="settings"/> onto the shader. Shared by the terminal and the home
    /// screen thumbnails; output geometry is set separately with <see cref="SetOutputGeometry"/>.
    /// </summary>
    public void ApplySettings(CrtSettings settings)
    {
        ScanlineIntensity = settings.ScanlineIntensity;
        Curvature = settings.Curvature;
        MaskIntensity = settings.MaskIntensity;
        MaskPitch = Math.Max(1.0, settings.MaskPitch);
        Glow = settings.Glow;
        Vignette = settings.Vignette;
        Brightness = settings.Brightness;
        Aberration = settings.Aberration;
        Flicker = settings.Flicker;
        TintAmount = settings.TintAmount;
        Tint = ParseTint(settings.TintColor);
        Overscan = settings.Overscan;
        BloomThreshold = settings.BloomThreshold;
        BeamWidth = Math.Max(0.05, settings.BeamWidth);
        Interlace = settings.Interlace;
        VerticalHold = settings.VerticalHold;
        Noise = settings.Noise;
        ScanSweep = settings.ScanSweep;
    }

    /// <summary>
    /// Feeds the shader the surface size in real device pixels. Scanline and
    /// grille pitch are specified in output pixels so they stay crisp however
    /// the surface is sized or whatever the monitor DPI is.
    /// </summary>
    public void SetOutputGeometry(double widthPx, double heightPx, double scanlinePitch) =>
        SetOutputGeometry(widthPx, heightPx, new Rect(0, 0, 1, 1), scanlinePitch);

    /// <summary>
    /// As above, but the tube covers only <paramref name="picture"/> — given as fractions of the element — so a
    /// letterboxed picture gets its own curvature, vignette, raster and grille while the bands stay plain.
    /// </summary>
    public void SetOutputGeometry(double widthPx, double heightPx, Rect picture, double scanlinePitch)
    {
        double w = Math.Max(1.0, widthPx);
        double h = Math.Max(1.0, heightPx);

        if (picture.IsEmpty || !(picture.Width > 0) || !(picture.Height > 0)
            || double.IsNaN(picture.X) || double.IsNaN(picture.Y))
            picture = new Rect(0, 0, 1, 1);
        double fx = Math.Clamp(picture.X, 0.0, 0.999);
        double fy = Math.Clamp(picture.Y, 0.0, 0.999);
        double fw = Math.Min(picture.Width, 1.0 - fx);
        double fh = Math.Min(picture.Height, 1.0 - fy);

        double pw = Math.Max(1.0, w * fw);
        double ph = Math.Max(1.0, h * fh);

        // Texel size is of the input, which is always the whole element.
        TexelSize = new Size(1.0 / w, 1.0 / h);
        PictureRect = new Point4D(fx, fy, fw, fh);
        OutputSize = new Size(pw, ph);
        // One bright band per scanlinePitch device pixels: the shader's cosine
        // completes ScanlineCount cycles over the picture height, and one cycle
        // is one line plus its gap.
        ScanlineCount = ph / Math.Max(1.0, scanlinePitch);
    }

    /// <summary>
    /// Flicker, interlace, the rolling bar and the static all read the Time
    /// uniform, so the clock has to tick if any of them is in play.
    /// </summary>
    public static bool IsAnimated(CrtSettings settings) =>
        settings.Flicker > 0
        || settings.Interlace > 0
        || settings.VerticalHold > 0
        || settings.Noise > 0
        || settings.ScanSweep > 0;

    /// <summary>
    /// A monochrome "phosphor" effect: only the tint stage engaged (luminance times <paramref name="tint"/>), every
    /// other stage at its neutral value. Null where ps_3_0 isn't available.
    /// </summary>
    public static CrtShaderEffect? CreateTintOnly(Color tint)
    {
        if (!IsSupported)
            return null;

        return new CrtShaderEffect
        {
            Tint = tint,
            TintAmount = 1,
            Brightness = 1.2, // luminance alone reads a little dim next to the color picture
            Curvature = 0,
            Overscan = 0,
            ScanlineIntensity = 0,
            ScanlineCount = 1,
            BeamWidth = 1,
            MaskIntensity = 0,
            MaskPitch = 3,
            Glow = 0,
            BloomThreshold = 1,
            Vignette = 0,
            Aberration = 0,
            Flicker = 0,
            Interlace = 0,
            VerticalHold = 0,
            Noise = 0,
            ScanSweep = 0
        };
    }

    private static Color ParseTint(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Colors.White;
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color parsed) return parsed;
        }
        catch (FormatException) { }
        return Colors.White;
    }
}
