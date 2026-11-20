using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace TERMinator.Windows.Controls;

/// <summary>
/// Old-school cracktro for the About box. Back to front: a parallax starfield, planets and the bouncing
/// TERMinator logo; the splash art as a real 3D card tumbling on all three axes while it zooms in and out; then a
/// rainbow sine-wave scroller running right to left, a water reflection under it and color-cycling edge lines.
/// The two flat layers are drawn in OnRender and the card lives in a Viewport3D between them; all of it is updated
/// once per frame while the control is loaded.
/// </summary>
public sealed class CracktroScroller : Grid
{
    private const double ScrollSpeed = 140;     // px per second
    private const double ScrollerFontSize = 32;
    private const double WaveAmplitude = 20;
    private const double ScrollerCenterY = 128; // middle of the sine wave
    private const double WaterY = 178;          // where the reflection starts
    private const double LogoWidth = 290;
    private const double SplashWidth = 88;      // the splash art card (640×800 art) at zoom 1
    private const double SplashHeight = 110;
    private const double CameraFieldOfView = 45;
    private const double FlyByFirst = 9;        // seconds until the first fly-past
    private const double FlyByEvery = 17;       // then one every this many seconds
    private const double FlyByDuration = 3.2;   // flying at the camera
    private const double FlyByGone = 0.8;       // out of sight behind the camera
    private const double FlyByReturn = 2.6;     // coming back in from far away

    private readonly string _text;
    private readonly Stopwatch _clock = new();
    private readonly Dictionary<char, (Geometry Glyph, double Advance)> _glyphs = new();
    private double _textWidth;
    private double _glyphTop;
    private BitmapSource? _logo;

    private readonly (double X, double Y, int Layer)[] _stars;

    private readonly DrawLayer _backLayer;
    private readonly DrawLayer _frontLayer;
    private readonly PerspectiveCamera _camera = new()
    {
        FieldOfView = CameraFieldOfView,
        LookDirection = new Vector3D(0, 0, -1),
        UpDirection = new Vector3D(0, 1, 0)
    };
    private readonly AxisAngleRotation3D _tumbleX = new(new Vector3D(1, 0, 0), 0);
    private readonly AxisAngleRotation3D _tumbleY = new(new Vector3D(0, 1, 0), 0);
    private readonly AxisAngleRotation3D _tumbleZ = new(new Vector3D(0, 0, 1), 0);
    private readonly TranslateTransform3D _splashPosition = new();

    public CracktroScroller(string text)
    {
        _text = text;
        Height = 220;
        ClipToBounds = true;
        Background = Brushes.Black;

        var rng = new Random(1989);
        _stars = new (double, double, int)[140];
        for (int i = 0; i < _stars.Length; i++)
            _stars[i] = (rng.NextDouble() * 2000, rng.NextDouble() * 220, rng.Next(3));


        _backLayer = new DrawLayer(DrawBack);
        _frontLayer = new DrawLayer(DrawFront);
        var viewport = new Viewport3D { Camera = _camera, IsHitTestVisible = false, ClipToBounds = true };
        if (BuildSplashCard() is { } card)
            viewport.Children.Add(card);

        Children.Add(_backLayer);
        Children.Add(viewport);
        Children.Add(_frontLayer);

        Loaded += (_, _) =>
        {
            _clock.Start();
            CompositionTarget.Rendering += OnFrame;
        };
        Unloaded += (_, _) =>
        {
            CompositionTarget.Rendering -= OnFrame;
            _clock.Stop();
        };
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        UpdateSplashCard(_clock.Elapsed.TotalSeconds);
        UpdateShooter(_clock.Elapsed.TotalSeconds);
        _backLayer.InvalidateVisual();
        _frontLayer.InvalidateVisual();
    }

    // ================================================================ back layer

    private void DrawBack(DrawingContext dc)
    {
        double width = ActualWidth;
        if (width <= 0 || ActualHeight <= 0)
            return;
        double t = _clock.Elapsed.TotalSeconds;

        DrawStars(dc, width, t);
        DrawPlanets(dc, width, t);
        DrawLogo(dc, width, t);
    }

    /// <summary>A background planet. Start staggers where it is in its crossing; Speed (px/s) gives the parallax.</summary>
    private sealed record Planet(double Start, double Y, double Radius, double Speed, Color Base, Color[] Bands, Color Glow,
                                 bool Ring, (double X, double Y, double R)[] Craters);

    // Slowest (farthest) first, so nearer planets pass in front
    private static readonly Planet[] Planets =
    [
        new(0.15, 150, 12, 4, Color.FromRgb(0x5A, 0x9B, 0xFF), [], Color.FromRgb(0x88, 0xCC, 0xFF), false, []),   // ice world
        new(0.75, 58, 7, 6, Color.FromRgb(0xB0, 0x7C, 0xE0), [], Color.FromRgb(0xB0, 0x7C, 0xE0), false,
            [(-2, -1, 1.5), (2.5, 2, 1.2)]),                                                                         // little moon
        new(0.55, 118, 30, 9, Color.FromRgb(0xD9, 0x9A, 0x5B),
            [Color.FromRgb(0xB8, 0x73, 0x33), Color.FromRgb(0xEA, 0xC0, 0x8A), Color.FromRgb(0x9C, 0x5A, 0x2E), Color.FromRgb(0xE0, 0xA9, 0x6D)],
            Color.FromRgb(0xFF, 0xCC, 0x88), true, []),                                                              // ringed gas giant
        new(0.02, 46, 18, 13, Color.FromRgb(0xC8, 0x50, 0x3C), [], Color.FromRgb(0xFF, 0x77, 0x55), false,
            [(-6, -4, 3), (5, 3, 2.5), (-2, 8, 2), (8, -6, 1.6)]),                                                 // red rock
        new(0.9, 172, 15, 17, Color.FromRgb(0x2F, 0xB8, 0xA0), [], Color.FromRgb(0x66, 0xFF, 0xDD), false, [])     // teal world
    ];

    private static readonly Brush PlanetShade = CreatePlanetShade();
    private static readonly Pen RingOuterPen = FrozenPen(Color.FromArgb(0xB0, 0xE0, 0xCC, 0xA0), 2.5);
    private static readonly Pen RingInnerPen = FrozenPen(Color.FromArgb(0x80, 0xA8, 0x88, 0x60), 1.2);

    private static Brush CreatePlanetShade()
    {
        // Lit from the upper left: a soft highlight fading to a dark night side at the rim
        var shade = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.32, 0.3),
            Center = new Point(0.4, 0.38),
            RadiusX = 0.75,
            RadiusY = 0.75
        };
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF), 0));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x00, 0x00, 0x00), 0.35));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0xC8, 0x00, 0x00, 0x00), 0.95));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0xE6, 0x00, 0x00, 0x00), 1));
        shade.Freeze();
        return shade;
    }

    private static void DrawPlanets(DrawingContext dc, double width, double t)
    {
        dc.PushOpacity(0.8); // background: never louder than the foreground
        foreach (var planet in Planets)
        {
            double r = planet.Radius;
            double cycle = width + 2 * r + 160;
            double cx = width + r + 80 - (t * planet.Speed + planet.Start * cycle) % cycle;
            if (cx < -r * 2 - 10 || cx > width + r * 2 + 10)
                continue;
            var center = new Point(cx, planet.Y);

            var glow = new RadialGradientBrush();
            glow.GradientStops.Add(new GradientStop(Color.FromArgb(0x55, planet.Glow.R, planet.Glow.G, planet.Glow.B), 0.78));
            glow.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, planet.Glow.R, planet.Glow.G, planet.Glow.B), 1));
            dc.DrawEllipse(glow, null, center, r * 1.3, r * 1.3);

            if (planet.Ring)
                DrawRingHalf(dc, center, r, back: true);

            dc.PushClip(new EllipseGeometry(center, r, r));
            dc.DrawRectangle(new SolidColorBrush(planet.Base), null, new Rect(cx - r, planet.Y - r, 2 * r, 2 * r));
            if (planet.Bands.Length > 0)
            {
                const int stripes = 9;
                double stripeHeight = 2 * r / stripes;
                for (int i = 0; i < stripes; i += 2)
                {
                    var band = planet.Bands[i / 2 % planet.Bands.Length];
                    double wobble = Math.Sin(i * 1.7) * stripeHeight * 0.3;
                    dc.DrawRectangle(new SolidColorBrush(band), null,
                                     new Rect(cx - r, planet.Y - r + i * stripeHeight + wobble, 2 * r, stripeHeight * 0.9));
                }
            }
            foreach (var (x, y, craterRadius) in planet.Craters)
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x70, 0x00, 0x00, 0x00)), null,
                               new Point(cx + x, planet.Y + y), craterRadius, craterRadius);
            dc.DrawEllipse(PlanetShade, null, center, r, r);
            dc.Pop();

            if (planet.Ring)
                DrawRingHalf(dc, center, r, back: false);
        }
        dc.Pop();
    }

    /// <summary>One half of a tilted ring: the far half goes behind the planet, the near half in front.</summary>
    private static void DrawRingHalf(DrawingContext dc, Point center, double r, bool back)
    {
        dc.PushTransform(new RotateTransform(-18, center.X, center.Y));
        dc.PushClip(new RectangleGeometry(back
            ? new Rect(center.X - 3 * r, center.Y - 3 * r, 6 * r, 3 * r)
            : new Rect(center.X - 3 * r, center.Y, 6 * r, 3 * r)));
        dc.DrawEllipse(null, RingOuterPen, center, r * 1.9, r * 0.45);
        dc.DrawEllipse(null, RingInnerPen, center, r * 1.55, r * 0.33);
        dc.Pop();
        dc.Pop();
    }

    private void DrawStars(DrawingContext dc, double width, double t)
    {
        foreach (var (x, y, layer) in _stars)
        {
            double speed = 25 + layer * 55;
            double sx = width - (x + t * speed) % (width + 4);
            byte shade = (byte)(90 + layer * 80);
            double size = layer == 2 ? 2 : 1;
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(shade, shade, shade)), null, new Rect(sx, y, size, size));
        }
    }

    private void DrawLogo(DrawingContext dc, double width, double t)
    {
        _logo ??= LoadLumaKeyedLogo();
        if (_logo == null)
            return;

        double logoHeight = LogoWidth * _logo.PixelHeight / _logo.PixelWidth;
        double x = (width - LogoWidth) / 2 + Math.Sin(t * 0.9) * (width - LogoWidth) * 0.35;
        double y = 4 + (1 - Math.Abs(Math.Sin(t * 2.4))) * 16; // bounces like a ball off the top of the scroller
        dc.DrawImage(_logo, new Rect(x, y, LogoWidth, logoHeight));
    }

    // ================================================================ 3D splash card

    /// <summary>The splash art as a flat 3D card: the art on the front, a darker copy on the back, lit from the viewer.</summary>
    private ModelVisual3D? BuildSplashCard()
    {
        try
        {
            var art = new BitmapImage(new Uri("pack://application:,,,/Assets/splash_screen.png"));
            art.Freeze();

            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection
                {
                    new(-SplashWidth / 2, -SplashHeight / 2, 0), new(SplashWidth / 2, -SplashHeight / 2, 0),
                    new(SplashWidth / 2, SplashHeight / 2, 0), new(-SplashWidth / 2, SplashHeight / 2, 0)
                },
                TextureCoordinates = new PointCollection { new(0, 1), new(1, 1), new(1, 0), new(0, 0) },
                TriangleIndices = new Int32Collection { 0, 1, 2, 0, 2, 3 }
            };

            var transform = new Transform3DGroup();
            transform.Children.Add(new RotateTransform3D(_tumbleX));
            transform.Children.Add(new RotateTransform3D(_tumbleY));
            transform.Children.Add(new RotateTransform3D(_tumbleZ));
            transform.Children.Add(_splashPosition);

            // Lit art plus a self-lit (emissive) copy on top: lighting alone only ever darkens the art, so the emissive
            // half keeps it bright at every angle while the lit half still gives it some shading as it turns
            var front = new MaterialGroup();
            front.Children.Add(new DiffuseMaterial(new ImageBrush(art)));
            front.Children.Add(new EmissiveMaterial(new ImageBrush(art) { Opacity = 0.5 }));
            var back = new MaterialGroup();
            back.Children.Add(new DiffuseMaterial(new ImageBrush(art)) { Color = Color.FromRgb(0xB0, 0xB0, 0xB0) });
            back.Children.Add(new EmissiveMaterial(new ImageBrush(art) { Opacity = 0.35 }));

            var card = new GeometryModel3D(mesh, front) { BackMaterial = back, Transform = transform };

            // Ambient keeps it readable edge-on; the light from the viewer brightens it as it faces us
            var scene = new Model3DGroup();
            scene.Children.Add(new AmbientLight(Color.FromRgb(0x90, 0x90, 0x90)));
            scene.Children.Add(new DirectionalLight(Color.FromRgb(0xA0, 0xA0, 0xA0), new Vector3D(0.25, -0.3, -1)));
            scene.Children.Add(card);
            return new ModelVisual3D { Content = scene };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Tumbles the card on all three axes and flies it toward and away from the camera, keeping it on screen and above
    /// the water. World units are screen pixels at depth 0.
    /// </summary>
    private void UpdateSplashCard(double t)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        double cameraDistance = width / 2 / Math.Tan(CameraFieldOfView / 2 * Math.PI / 180);
        _camera.Position = new Point3D(0, 0, cameraDistance);

        // Zoom: mostly far away, then a swoop in close
        double swoop = 0.5 + 0.5 * Math.Sin(t * 0.55);
        double scale = 0.45 + 0.8 * swoop * swoop;
        double depth = cameraDistance * (1 - 1 / scale);

        // Keep the whole card (up to its half-diagonal when rolled) inside the screen and above the waterline
        double reach = Math.Sqrt(SplashWidth * SplashWidth + SplashHeight * SplashHeight) / 2 * scale;
        double screenX = width / 2 + Math.Sin(t * 0.63) * Math.Max(0, width / 2 - reach);
        double middleY = WaterY / 2;
        double screenY = middleY + Math.Sin(t * 1.21) * Math.Max(0, middleY - reach);

        double offsetX = (screenX - width / 2) / scale;
        double offsetY = (height / 2 - screenY) / scale;

        // Every so often it breaks off and flies straight at us, past the camera and out of sight, then shoots back
        // in from far away and picks up its usual drift
        if (t >= FlyByFirst)
        {
            double local = (t - FlyByFirst) % FlyByEvery;
            if (local < FlyByDuration)
            {
                double p = local / FlyByDuration;
                double ease = p * p; // gently accelerates toward the camera
                depth += (cameraDistance * 1.2 - depth) * ease;
                offsetX *= 1 - Math.Min(1, p * 1.6);
                offsetY *= 1 - Math.Min(1, p * 1.6);
            }
            else if (local < FlyByDuration + FlyByGone)
            {
                depth = cameraDistance * 1.2; // behind the camera: not drawn
            }
            else if (local < FlyByDuration + FlyByGone + FlyByReturn)
            {
                double p = (local - FlyByDuration - FlyByGone) / FlyByReturn;
                double ease = 1 - Math.Pow(1 - p, 3); // decelerates into place
                double farDepth = -cameraDistance * 14;
                depth = farDepth + (depth - farDepth) * ease;
                offsetX *= ease;
                offsetY *= ease;
            }
        }

        _splashPosition.OffsetX = offsetX;
        _splashPosition.OffsetY = offsetY;
        _splashPosition.OffsetZ = depth;

        _tumbleY.Angle = t * 97 % 360;
        _tumbleX.Angle = t * 53 % 360;
        _tumbleZ.Angle = t * 31 % 360;
    }

    // ================================================================ shooter

    // A little Gradius-style ship on the left: it bobs around, steers toward the next enemy and keeps firing; waves of
    // spinning fans snake in from the right, some shoot pellets back, and hits burst into sparks and a shock ring.

    private sealed class Shot { public double X, Y, Vy; }
    private sealed class Enemy { public double X, Y, BaseY; public bool Fired; }
    private sealed class Pellet { public double X, Y, Vx, Vy; }
    private sealed class Spark { public double X, Y, Vx, Vy, Age, Life; public Color Color; }
    private sealed class ShockRing { public double X, Y, Age; public Color Color = Color.FromRgb(0xFF, 0xDD, 0x88); }
    private sealed class PowerUp { public double X, Y, BaseY; }
    private sealed class Popup { public double X, Y, Age; public string Text = ""; }

    private const int MaxFireLevel = 4;              // single, double, triple, quad
    private const double MaxLevelHoldSeconds = 8;    // then it powers back down so the cycle repeats
    private const double PowerUpSpeed = 80;
    private const double DiagonalShotVy = 110;
    private static readonly string[] FireLevelNames = ["", "SINGLE", "DOUBLE", "TRIPLE", "QUAD"];
    private static readonly Brush CapsuleBrush = FrozenBrush(Color.FromRgb(0xFF, 0x33, 0x22));
    private static readonly Pen CapsulePen = FrozenPen(Color.FromRgb(0xFF, 0xDD, 0x66), 1);
    private static readonly Brush CapsuleShineBrush = FrozenBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));
    private static readonly Typeface PopupTypeface =
        new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private const double ShipTop = 26;
    private const double ShipBottom = 166;
    private const double ShotSpeed = 460;
    private const double EnemySpeed = 105;
    private const double PelletSpeed = 120;

    private static readonly Geometry ShipHull = FrozenPolygon((15, 0), (4, -3), (-9, -4), (-13, -2), (-13, 2), (-9, 4), (4, 3));
    private static readonly Geometry ShipWings = FrozenGeometry(
        Polygon((2, -3), (-8, -10), (-11, -10), (-6, -3)),
        Polygon((2, 3), (-8, 10), (-11, 10), (-6, 3)));
    private static readonly Geometry FanGeometry = FrozenGeometry(Enumerable.Range(0, 4).Select(i =>
    {
        double a = i * Math.PI / 2;
        return Polygon((0, 0), (Math.Cos(a) * 9, Math.Sin(a) * 9), (Math.Cos(a + 0.7) * 6, Math.Sin(a + 0.7) * 6));
    }).ToArray());

    private static readonly Brush HullBrush = FrozenBrush(Color.FromRgb(0xE0, 0xE0, 0xF0));
    private static readonly Pen HullPen = FrozenPen(Color.FromRgb(0x5A, 0x5A, 0x7A), 0.8);
    private static readonly Brush WingBrush = FrozenBrush(Color.FromRgb(0x22, 0xE6, 0xFF));
    private static readonly Pen WingPen = FrozenPen(Color.FromRgb(0x0A, 0x6A, 0x80), 0.8);
    private static readonly Brush CockpitBrush = FrozenBrush(Color.FromRgb(0xFF, 0x2B, 0xD6));
    private static readonly Brush FlameOuterBrush = FrozenBrush(Color.FromRgb(0xFF, 0x8A, 0x00));
    private static readonly Brush FlameInnerBrush = FrozenBrush(Color.FromRgb(0xFF, 0xFF, 0xAA));
    private static readonly Brush ShotGlowBrush = FrozenBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0x55));
    private static readonly Brush ShotCoreBrush = FrozenBrush(Color.FromRgb(0xFF, 0xFF, 0xCC));
    private static readonly Brush FanBrush = FrozenBrush(Color.FromRgb(0xFF, 0xAA, 0x00));
    private static readonly Pen FanPen = FrozenPen(Color.FromRgb(0xFF, 0x33, 0x33), 1);
    private static readonly Brush PelletBrush = FrozenBrush(Color.FromRgb(0xFF, 0x55, 0xFF));
    private static readonly Color[] SparkColors =
        [Color.FromRgb(0xFF, 0xFF, 0xAA), Color.FromRgb(0xFF, 0xAA, 0x00), Color.FromRgb(0xFF, 0x55, 0x55)];

    private readonly List<Shot> _shots = [];
    private readonly List<Enemy> _enemies = [];
    private readonly List<Pellet> _pellets = [];
    private readonly List<Spark> _sparks = [];
    private readonly List<ShockRing> _rings = [];
    private readonly List<PowerUp> _powerUps = [];
    private readonly List<Popup> _popups = [];
    private int _fireLevel = 1;
    private double _maxLevelSince;
    private double _nextPowerUpTime = 2.0;
    private readonly Random _rng = new();
    private double _shipX = 42, _shipY = 95;
    private double _lastShooterTime;
    private double _nextShotTime;
    private double _nextWaveTime = 0.8;
    private int _waveSpawnsLeft;
    private double _nextSpawnTime;
    private double _waveBaseY;

    private void UpdateShooter(double t)
    {
        double width = ActualWidth;
        if (width <= 0)
            return;
        double dt = Math.Clamp(t - _lastShooterTime, 0, 0.05);
        _lastShooterTime = t;

        // Waves of five fans, snaking in along the same curve
        if (t >= _nextWaveTime)
        {
            _waveSpawnsLeft = 5;
            _nextSpawnTime = t;
            _waveBaseY = 45 + _rng.NextDouble() * 105;
            _nextWaveTime = t + 2.6 + _rng.NextDouble() * 1.4;
        }
        if (_waveSpawnsLeft > 0 && t >= _nextSpawnTime)
        {
            _enemies.Add(new Enemy { X = width + 12, Y = _waveBaseY, BaseY = _waveBaseY });
            _waveSpawnsLeft--;
            _nextSpawnTime = t + 0.2;
        }

        foreach (var enemy in _enemies)
        {
            enemy.X -= EnemySpeed * dt;
            enemy.Y = enemy.BaseY + Math.Sin(enemy.X * 0.035) * 24;
            if (!enemy.Fired && enemy.X < width * 0.8 && enemy.X > _shipX + 80 && _rng.NextDouble() < 0.012)
            {
                enemy.Fired = true;
                double dx = _shipX - enemy.X, dy = _shipY - enemy.Y;
                double length = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
                _pellets.Add(new Pellet { X = enemy.X, Y = enemy.Y, Vx = dx / length * PelletSpeed, Vy = dy / length * PelletSpeed });
            }
        }
        _enemies.RemoveAll(enemy => enemy.X < -20);

        // Power-up capsules drift in every couple of seconds, bobbing a little
        if (t >= _nextPowerUpTime)
        {
            double y = 40 + _rng.NextDouble() * 120;
            _powerUps.Add(new PowerUp { X = width + 10, Y = y, BaseY = y });
            _nextPowerUpTime = t + 1.8 + _rng.NextDouble() * 0.8;
        }
        foreach (var powerUp in _powerUps)
        {
            powerUp.X -= PowerUpSpeed * dt;
            powerUp.Y = powerUp.BaseY + Math.Sin(t * 3 + powerUp.BaseY) * 6;
        }

        // The ship drifts side to side and steers for the next capsule once it's close, otherwise the next enemy in
        // line (or cruises when the sky is clear)
        _shipX = 42 + Math.Sin(t * 0.7) * 16;
        var nextPowerUp = _powerUps.Where(powerUp => powerUp.X > _shipX).MinBy(powerUp => powerUp.X);
        var nextEnemy = _enemies.Where(enemy => enemy.X > _shipX + 30).MinBy(enemy => enemy.X);
        double? targetY = nextPowerUp != null && nextPowerUp.X < width * 0.7 ? nextPowerUp.Y : nextEnemy?.Y ?? nextPowerUp?.Y;
        double desiredY = Math.Clamp(targetY ?? 95 + Math.Sin(t * 0.9) * 45, ShipTop, ShipBottom);
        _shipY += Math.Clamp(desiredY - _shipY, -95 * dt, 95 * dt);

        foreach (var powerUp in _powerUps)
        {
            if (Math.Abs(powerUp.X - _shipX) >= 14 || Math.Abs(powerUp.Y - _shipY) >= 12)
                continue;
            powerUp.X = -100;
            string label = "MAX";
            if (_fireLevel < MaxFireLevel)
            {
                _fireLevel++;
                label = FireLevelNames[_fireLevel];
                if (_fireLevel == MaxFireLevel)
                    _maxLevelSince = t;
            }
            _rings.Add(new ShockRing { X = _shipX, Y = _shipY, Color = Color.FromRgb(0x55, 0xFF, 0xFF) });
            _popups.Add(new Popup { X = _shipX, Y = _shipY - 14, Text = label });
        }
        _powerUps.RemoveAll(powerUp => powerUp.X < -15);

        if (_fireLevel == MaxFireLevel && t - _maxLevelSince > MaxLevelHoldSeconds)
        {
            _fireLevel = 1;
            _popups.Add(new Popup { X = _shipX, Y = _shipY - 14, Text = "POWER DOWN" });
        }

        if (t >= _nextShotTime)
        {
            double noseX = _shipX + 15;
            switch (_fireLevel)
            {
                case 1:
                    Fire(noseX, _shipY, 0);
                    break;
                case 2:
                    Fire(noseX, _shipY - 4, 0);
                    Fire(noseX, _shipY + 4, 0);
                    break;
                case 3:
                    Fire(noseX, _shipY, 0);
                    Fire(noseX, _shipY, -DiagonalShotVy);
                    Fire(noseX, _shipY, DiagonalShotVy);
                    break;
                default:
                    Fire(noseX, _shipY - 4, 0);
                    Fire(noseX, _shipY + 4, 0);
                    Fire(noseX, _shipY, -DiagonalShotVy);
                    Fire(noseX, _shipY, DiagonalShotVy);
                    break;
            }
            _nextShotTime = t + 0.2;
        }
        foreach (var shot in _shots)
        {
            shot.X += ShotSpeed * dt;
            shot.Y += shot.Vy * dt;
        }

        foreach (var popup in _popups)
        {
            popup.Age += dt;
            popup.Y -= 25 * dt;
        }
        _popups.RemoveAll(popup => popup.Age >= 0.9);

        foreach (var pellet in _pellets)
        {
            pellet.X += pellet.Vx * dt;
            pellet.Y += pellet.Vy * dt;
            if (Math.Abs(pellet.X - _shipX) < 9 && Math.Abs(pellet.Y - _shipY) < 6)
            {
                Burst(pellet.X, pellet.Y, 4, ring: false); // soaks it up on the shields
                pellet.X = -100;
            }
        }
        _pellets.RemoveAll(pellet => pellet.X < -10 || pellet.X > width + 10 || pellet.Y < -10 || pellet.Y > 230);

        // Hits
        foreach (var shot in _shots)
        {
            var hit = _enemies.FirstOrDefault(enemy => Math.Abs(enemy.X - shot.X) < 10 && Math.Abs(enemy.Y - shot.Y) < 9);
            if (hit == null)
                continue;
            Burst(hit.X, hit.Y, 14, ring: true);
            _enemies.Remove(hit);
            shot.X = width + 100;
        }
        _shots.RemoveAll(shot => shot.X > width + 10 || shot.Y < -10 || shot.Y > 230);

        foreach (var spark in _sparks)
        {
            spark.Age += dt;
            spark.X += spark.Vx * dt;
            spark.Y += spark.Vy * dt;
            spark.Vx *= 0.97;
            spark.Vy *= 0.97;
        }
        _sparks.RemoveAll(spark => spark.Age >= spark.Life);
        foreach (var ring in _rings)
            ring.Age += dt;
        _rings.RemoveAll(ring => ring.Age >= 0.35);
    }

    private void Fire(double x, double y, double vy) => _shots.Add(new Shot { X = x, Y = y, Vy = vy });

    private void Burst(double x, double y, int count, bool ring)
    {
        for (int i = 0; i < count; i++)
        {
            double angle = _rng.NextDouble() * Math.PI * 2;
            double speed = 40 + _rng.NextDouble() * 120;
            _sparks.Add(new Spark
            {
                X = x, Y = y,
                Vx = Math.Cos(angle) * speed, Vy = Math.Sin(angle) * speed,
                Life = 0.3 + _rng.NextDouble() * 0.3,
                Color = SparkColors[_rng.Next(SparkColors.Length)]
            });
        }
        if (ring)
            _rings.Add(new ShockRing { X = x, Y = y });
    }

    private void DrawShooter(DrawingContext dc, double t)
    {
        foreach (var pellet in _pellets)
        {
            dc.DrawEllipse(PelletBrush, null, new Point(pellet.X, pellet.Y), 3, 3);
            dc.DrawEllipse(Brushes.White, null, new Point(pellet.X, pellet.Y), 1.2, 1.2);
        }

        foreach (var powerUp in _powerUps)
        {
            double pulse = 0.5 + 0.5 * Math.Sin(t * 10);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(0x40 + 0x50 * pulse), 0x55, 0xFF, 0xFF)), null,
                           new Point(powerUp.X, powerUp.Y), 11, 11);
            dc.DrawRoundedRectangle(CapsuleBrush, CapsulePen, new Rect(powerUp.X - 7, powerUp.Y - 5, 14, 10), 5, 5);
            dc.DrawRectangle(CapsuleShineBrush, null, new Rect(powerUp.X - 4, powerUp.Y - 3, 5, 1.5));
        }

        foreach (var shot in _shots)
        {
            bool angled = shot.Vy != 0;
            if (angled)
                dc.PushTransform(new RotateTransform(Math.Atan2(shot.Vy, ShotSpeed) * 180 / Math.PI, shot.X, shot.Y));
            dc.DrawRectangle(ShotGlowBrush, null, new Rect(shot.X - 3, shot.Y - 2.5, 18, 5));
            dc.DrawRectangle(ShotCoreBrush, null, new Rect(shot.X, shot.Y - 1, 12, 2));
            if (angled)
                dc.Pop();
        }

        foreach (var enemy in _enemies)
        {
            dc.PushTransform(new TranslateTransform(enemy.X, enemy.Y));
            dc.PushTransform(new RotateTransform(t * 480 % 360));
            dc.DrawGeometry(FanBrush, FanPen, FanGeometry);
            dc.Pop();
            dc.DrawEllipse(Brushes.White, null, new Point(0, 0), 2, 2);
            dc.Pop();
        }

        // The ship, with a flickering engine flame
        dc.PushTransform(new TranslateTransform(_shipX, _shipY));
        double flame = 5 + _rng.NextDouble() * 6;
        dc.DrawGeometry(FlameOuterBrush, null, FrozenPolygon((-13, -2.5), (-13 - flame, 0), (-13, 2.5)));
        dc.DrawGeometry(FlameInnerBrush, null, FrozenPolygon((-13, -1.2), (-13 - flame * 0.55, 0), (-13, 1.2)));
        dc.DrawGeometry(WingBrush, WingPen, ShipWings);
        dc.DrawGeometry(HullBrush, HullPen, ShipHull);
        dc.DrawEllipse(CockpitBrush, null, new Point(3, -1), 3, 1.6);
        dc.Pop();

        foreach (var spark in _sparks)
        {
            byte alpha = (byte)(255 * (1 - spark.Age / spark.Life));
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(alpha, spark.Color.R, spark.Color.G, spark.Color.B)), null,
                             new Rect(spark.X - 1, spark.Y - 1, 2, 2));
        }
        foreach (var ring in _rings)
        {
            byte alpha = (byte)(255 * (1 - ring.Age / 0.35));
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, ring.Color.R, ring.Color.G, ring.Color.B)), 1.5);
            double radius = 4 + ring.Age * 70;
            dc.DrawEllipse(null, pen, new Point(ring.X, ring.Y), radius, radius);
        }

        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var popup in _popups)
        {
            byte alpha = (byte)(255 * Math.Min(1, 2.5 * (1 - popup.Age / 0.9)));
            var text = new FormattedText(popup.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, PopupTypeface, 11,
                                         new SolidColorBrush(Color.FromArgb(alpha, 0x55, 0xFF, 0xFF)), pixelsPerDip);
            dc.DrawText(text, new Point(popup.X - text.Width / 2, popup.Y - text.Height / 2));
        }
    }

    private static PathFigure Polygon(params (double X, double Y)[] points)
    {
        var figure = new PathFigure { StartPoint = new Point(points[0].X, points[0].Y), IsClosed = true, IsFilled = true };
        figure.Segments.Add(new PolyLineSegment(points.Skip(1).Select(p => new Point(p.X, p.Y)), isStroked: true));
        return figure;
    }

    private static Geometry FrozenPolygon(params (double X, double Y)[] points) => FrozenGeometry(Polygon(points));

    private static Geometry FrozenGeometry(params PathFigure[] figures)
    {
        var geometry = new PathGeometry(figures);
        geometry.Freeze();
        return geometry;
    }

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(FrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    // ================================================================ front layer

    private void DrawFront(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        EnsureGlyphs();
        double t = _clock.Elapsed.TotalSeconds;

        DrawShooter(dc, t);

        // The scroller, with a dark drop shadow so it pops off the background
        double scroll = t * ScrollSpeed % (_textWidth + width);
        double startX = width - scroll;
        DrawScroller(dc, width, t, startX, reflection: false);

        // Water: a dark blue band with the scroller mirrored and rippling in it
        dc.PushClip(new RectangleGeometry(new Rect(0, WaterY, width, height - WaterY)));
        dc.DrawRectangle(new LinearGradientBrush(Color.FromArgb(0xD0, 0x02, 0x0A, 0x30), Color.FromArgb(0xF0, 0x00, 0x00, 0x08), 90),
                         null, new Rect(0, WaterY, width, height - WaterY));
        dc.PushTransform(new MatrixTransform(1, 0, 0, -1, 0, 2 * WaterY));
        dc.PushOpacity(0.32);
        DrawShooter(dc, t); // the ship, shots and enemies mirror in the water once they get low enough
        DrawScroller(dc, width, t, startX, reflection: true);
        dc.Pop();
        dc.Pop();
        dc.Pop();

        // Color-cycling lines along the top, the waterline and the bottom
        DrawRainbowLine(dc, width, 0, 2, t);
        DrawRainbowLine(dc, width, WaterY - 1, 1, t + 0.5);
        DrawRainbowLine(dc, width, height - 2, 2, t + 1);
    }

    private void DrawScroller(DrawingContext dc, double width, double t, double startX, bool reflection)
    {
        double x = startX;
        int index = 0;
        foreach (char c in _text)
        {
            var (glyph, advance) = Glyph(c);
            if (x > width)
                break;
            if (x + advance >= 0 && !char.IsWhiteSpace(c))
            {
                double wave = Math.Sin(x * 0.018 + t * 4.2) * WaveAmplitude;
                double y = ScrollerCenterY - _glyphTop + wave;
                double ripple = reflection ? Math.Sin(t * 6 + index * 0.9) * 2.5 : 0;
                var color = Hsv((x * 0.6 + t * 220) % 360, 0.85, 1);

                if (!reflection)
                {
                    dc.PushTransform(new TranslateTransform(x + 3, y + 3));
                    dc.DrawGeometry(Brushes.Black, null, glyph);
                    dc.Pop();
                }
                dc.PushTransform(new TranslateTransform(x + ripple, y));
                var fill = new LinearGradientBrush(Colors.White, color, 90);
                fill.GradientStops[0].Offset = 0.05;
                fill.GradientStops[1].Offset = 0.55;
                dc.DrawGeometry(fill, new Pen(new SolidColorBrush(Darken(color)), 1), glyph);
                dc.Pop();
            }
            x += advance;
            index++;
        }
    }

    private static void DrawRainbowLine(DrawingContext dc, double width, double y, double thickness, double t)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++)
            brush.GradientStops.Add(new GradientStop(Hsv((i * 60 + t * 180) % 360, 1, 1), i / 6.0));
        dc.DrawRectangle(brush, null, new Rect(0, y, width, thickness));
    }

    private void EnsureGlyphs()
    {
        if (_textWidth > 0)
            return;
        _textWidth = _text.Sum(c => Glyph(c).Advance);
        _glyphTop = Glyph('M').Glyph.Bounds.Height / 2 + Glyph('M').Glyph.Bounds.Top;
    }

    private (Geometry Glyph, double Advance) Glyph(char c)
    {
        if (_glyphs.TryGetValue(c, out var cached))
            return cached;

        var formatted = new FormattedText(c.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                          new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                                          ScrollerFontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var geometry = formatted.BuildGeometry(new Point(0, 0));
        geometry.Freeze();
        var entry = (geometry, formatted.WidthIncludingTrailingWhitespace);
        _glyphs[c] = entry;
        return entry;
    }

    // ================================================================ helpers

    /// <summary>The header logo with its black background keyed out (alpha = brightness), so stars show around it.</summary>
    private static BitmapSource? LoadLumaKeyedLogo()
    {
        try
        {
            var source = new FormatConvertedBitmap(
                new BitmapImage(new Uri("pack://application:,,,/Assets/header_logo.png")), PixelFormats.Bgra32, null, 0);
            int w = source.PixelWidth, h = source.PixelHeight;
            var pixels = new byte[w * h * 4];
            source.CopyPixels(pixels, w * 4, 0);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
                if (max == 0)
                {
                    pixels[i + 3] = 0;
                    continue;
                }
                for (int ch = 0; ch < 3; ch++)
                    pixels[i + ch] = (byte)(pixels[i + ch] * 255 / max);
                pixels[i + 3] = max;
            }
            var keyed = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            keyed.Freeze();
            return keyed;
        }
        catch
        {
            return null;
        }
    }

    private static Color Darken(Color c) => Color.FromRgb((byte)(c.R * 0.45), (byte)(c.G * 0.45), (byte)(c.B * 0.45));

    private static Color Hsv(double hue, double saturation, double value)
    {
        double c = value * saturation;
        double x = c * (1 - Math.Abs(hue / 60 % 2 - 1));
        double m = value - c;
        (double r, double g, double b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

    /// <summary>A flat layer drawn by a callback; the cracktro invalidates it every frame.</summary>
    private sealed class DrawLayer(Action<DrawingContext> draw) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc) => draw(dc);
    }
}
