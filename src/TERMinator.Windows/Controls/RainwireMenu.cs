using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WpfAnimatedGif;

namespace TERMinator.Windows.Controls;

/// <summary>
/// A Rainwire board's menus drawn by TERMinator itself (1.1.6; Rainwire docs/MENU_GFX.md, "Native menus (TERMinator
/// 1.1.6)"). The board sends the menu as Rainwire:UI messages (native/ui_bridge.c queues them, ConnectionManager polls
/// them): Hello once a call, Tick, Menu + Items, then Show; Hide gives the terminal back. The packets are Rainwire's
/// Menu module protocol (Rainwire modules/menu/src/protocol.h), unchanged, and this draws the same screen the module
/// (menumod.c) draws, in WPF:
///   the header picture (the board's GIF, still playing, or a PNG) full width, as tall as its rows on the text screen
///   the menu box: the title on its top border, "Esc Back" on its bottom one, the items in the menu's layout, each
///     label in its own colors (spans the board worked out), pulsing, shimmering, blinking where it says
///   the help line, and a status bar (the menu, the node, the clock, minutes left, the board)
/// Or, in the box's place, the board's Updates &amp; News (a Menu head with MU_MF_NEWS, then News + NewsItems; Rainwire
/// docs/MENU_GFX.md "Updates &amp; News"): the newest item larger, the older ones under an "Earlier" rule with their
/// dates in a column, wrapped and scrolled here, the stats strip under it; Enter, Esc, Space, Q or a click says Back.
/// Or a scene (1.1.6, RainwireScene.cs; Rainwire docs/SCENES.md): any screen as a tree of blocks, laid out here.
/// It never decides anything: it says which item was picked (Pick;i= its index, or key= a typed key), Back, and
/// Ping (active=1 when the caller did something) every 10 s; the board does the rest. Answers go out through Send.
/// </summary>
public sealed partial class RainwireMenu : Grid
{
    // ---- protocol.h ----
    private const int ProtoVersion = 3;
    private const uint None = 0xFF000000;
    private const byte LayoutColumns = 1, LayoutGrid = 2;
    private const byte PosLeft = 1, PosRight = 2;
    private const byte MfGradient = 0x01, MfBrackets = 0x02, MfRoot = 0x04, MfShadow = 0x08, MfRain = 0x10, MfNews = 0x20,
                       MfPage = 0x40, MfList = 0x80;
    private const int MaxPage = 2000, MaxList = 500;
    private const byte LfSubBelow = 0x01, LfBig = 0x02, LiHeading = 0x01, LiBold = 0x02, LiDim = 0x04;
    private const int VkChar = 0, VkLeft = 1, VkRight = 2, VkDelete = 3, VkBackspace = 4, VkTab = 5, VkUp = 6, VkDown = 7, VkF1 = 8;
    /// <summary>A page's colors (MU_PC_*) and a list's (MU_LC_*), the text screens' tokens.</summary>
    private enum Pc { PanelBg, Border, Title, Header, Text, Rule, Foot, Count }
    private enum Lc { PanelBg, Border, Title, Text, Dim, Bright, Accent, Accent2, Mark, Foot, Count }
    /// <summary>A form's colors (MU_FC_*), the text form's tokens.</summary>
    private enum Fc { FormBg, Border, Title, Label, LabelOn, FieldBg, FieldBgOn, FieldText, Marker, Hint, Error, Count }
    private const int MaxFields = 32, MaxValue = 1000, MaxPacket = 4000;
    private const byte FfSecret = 0x01, FfChoice = 0x02, FormSubmit = 1, FormCancel = 2, CForm = 7;
    /// <summary>A picture screen's colors (MU_XC_*), and its keys and chart kinds.</summary>
    private enum Xc { PanelBg, Border, Title, Text, Dim, Accent, Accent2, Grid, TabBg, TabFg, Count }
    private const int ScrPicture = 1;
    /// <summary>MuSPicture.hasChart (MU_PIC_*) and flags (MU_PICF_*): a chart, or an image (Rainwire's ANSI Studio:
    /// the picture the Picture message names, path= from hdr=), smooth or by whole pixels.</summary>
    private const byte PicChart = 1, PicImage = 2, PicfSmooth = 0x01;
    private const int VkEnter = 9, VkPgUp = 10, VkPgDn = 11, VkHome = 12, VkEnd = 13;
    private const byte CkBars = 0, CkStacked = 1, CkHbars = 2, CkLine = 3, CkHeat = 4, CkShare = 5, CkGauge = 6, CkSpark = 7;
    private const byte IfSeparator = 0x01, IfColumn = 0x02;
    private const byte FxShimmer = 1, FxPulse = 2, FxBlink = 3;
    private const int MaxItems = 120, MaxLines = 40, MaxNews = 60;
    private const byte NsLabelFirst = 0x01;
    private const int NewsLinks = 0x0001;   // MuSNews.flags: web addresses in the text are links
    private enum Mc
    {
        Bg, Text, Dim, Bright, Accent, Accent2, StatusBg, StatusText, StatusHint, BarTitle, BarClock, PanelTitle,
        PanelShadow, SelFg, SelBg, SelBg2, SelKey, SelMarker, MenuBg, MenuBorder, MenuKey, MenuBracket, MenuLabel,
        MenuTag, MenuHelp, RainHead, RainBody, RainTail, Count,
    }
    /// <summary>The sysop's settings for the next screen (MU_S_STYLE, the theme's gfx block; Rainwire docs/MENU_GFX.md
    /// "Drawing the style"): each at its default, today's look, until a Style sets it. Enums are their index in
    /// protocol.h's order.</summary>
    private sealed class Style
    {
        public int Valign, Shadow, Title, Font, Key, Sel, Fit;   // valign auto/top/middle/bottom; shadow soft/hard/none;
                                                                 // title border/inside/none; font sans/mono; key
                                                                 // auto/bracket/spaced/chip/none; sel bar/outline/glow/
                                                                 // underline; fit stretch/fit/none
        public double X, Y, Width, Radius = 6, Border = 1.5, Padding = 16, Opacity = 100, Size = 17, Height = 26, Gap,
                      SelRadius = 4, Dim = 10, Fade = 160;
        public bool Marker = true, Help = true, Status = true, Hover = true;
    }
    private const int StBoxValign = 1, StBoxX = 2, StBoxY = 3, StBoxWidth = 4, StBoxRadius = 5, StBoxBorder = 6,
                      StBoxPadding = 7, StBoxOpacity = 8, StBoxShadow = 9, StBoxTitle = 10, StRowsFont = 11,
                      StRowsSize = 12, StRowsHeight = 13, StRowsGap = 14, StRowsKey = 15, StSelectShape = 16,
                      StSelectMarker = 17, StSelectRadius = 18, StHeaderFit = 19, StHelp = 20, StStatus = 21, StDim = 22,
                      StFade = 23, StHover = 24;

    /// <summary>The news screen's colors (MU_NC_*), the theme's tokens as Rainwire's text news paints them.</summary>
    private enum Nc { PanelBg, Border, Title, LatestDate, LatestHead, LatestText, Rule, Date, Head, Text, Foot, StatValue, StatLabel, Count }

    /// <summary>The menu protocol version this draws: the ui= key in the Rainwire:Caps answer.</summary>
    public const int Version = ProtoVersion;

    /// <summary>The board screens this app draws itself: the uiscreens= key ('+' between them as more come).</summary>
    public const string Screens = "menu+dialog+news+page+list+form+picture+art+wire+weather+gadgets";

    private sealed record Span(uint Fg, uint Bg, byte Fx, string Text);

    private sealed record NewsItem(string Date, Span[] Title, Span[] Text);
    private sealed record NewsStat(bool LabelFirst, string Value, string Label);

    /// <summary>A piece of the laid-out news: text (Ft made once, unless it pulses or shimmers), or the Earlier rule
    /// (Rule: the line starts at X + W). Y is from the top of the news, before scrolling.</summary>
    private sealed class NewsRun
    {
        public double X, Y, W, H;
        public string Text = "";
        public Typeface Face = Ui;
        public double Size;
        public Color Fg;
        public uint Bg = None;
        public byte Fx;
        public FormattedText? Ft;
        public bool Rule;
        public string? Url;    // a web address at the run's start (MU_NEWS_LINKS), opened here when clicked
        public double LinkW;   // its width
    }

    /// <summary>A box over the menu that waits for a key (MU_S_DIALOG): Quote of the day and the like.</summary>
    private sealed record Dialog(string Title, string Foot, uint Bg, uint Border, uint Fg, uint FootFg, Span[][] Lines);

    private sealed class Item
    {
        public int Key;
        public uint KeyFg, KeyBg;
        public byte Flags;
        public Span[] Spans = [];
        public string Tag = "", Help = "";
        public Rect Box;        // where the layout put it (DIPs); Width 0: not drawn
        public bool Selectable => (Flags & (IfSeparator | IfColumn)) == 0;
    }

    private sealed class Head
    {
        public int Screen;   // MuSMenu.screen: MU_SCR_PICTURE, a screen the flags don't name
        public int Selected, Count, Layout, Columns, Position, Flags, Width, TileCols, TileRows, HdrRows, ScreenRows;
        public string Title = "";
        public uint[] Colors = new uint[(int)Mc.Count];
    }

    /// <summary>A reply for the board: the text after "Rainwire:UI;" (MainWindow wraps it in an APC and sends it).</summary>
    public event Action<string>? Send;

    /// <summary>Up over the terminal, with the keyboard.</summary>
    public bool IsUp { get; private set; }

    /// <summary>The menu went down (Hide, or the call ended): the keyboard goes back to the terminal.</summary>
    public event Action? Hidden;

    /// <summary>Where the terminal's picture is, in this control's coordinates (null: all of it). The header lands
    /// on the text screen's header rows: the picture leaves out the app's status bar and any letterbox bands.</summary>
    public Func<Rect?>? PictureRect { get; set; }

    /// <summary>TERMinator's Font smoothing (the terminal picture scaled smoothly): pixel-art headers follow it, so
    /// they look as the same art does on the text screen (crisp when off, soft when on).</summary>
    public bool SmoothPixels
    {
        get => _smoothPixels;
        set { _smoothPixels = value; ScaleHeader(); }
    }
    private bool _smoothPixels;
    private bool _headerPixelArt;

    /// <summary>How much darker than the theme's colors everything the menu draws is (sysop 2026-10-20: the graphical
    /// menus, header art included, read brighter than the text ones): one translucent black layer on top.</summary>
    private const double Dim = 0.10;

    private readonly Surface _surface;
    private readonly Overlay _overlay;   // the dialog, above the header picture (an Image over the surface)
    private readonly System.Windows.Shapes.Rectangle _dim = new()
    {
        Fill = new SolidColorBrush(Color.FromArgb((byte)(255 * Dim), 0, 0, 0)), IsHitTestVisible = false,
    };
    private readonly Image _header;
    private readonly DispatcherTimer _anim, _ping, _rainTick;
    /// <summary>Takes the picture down a moment after Hide: the terminal under it repaints on its own cycle, after
    /// the Hide is handled, so collapsing at once showed its previous screen for a frame (the sysop saw the connect
    /// screen's ANSI flash after answering "Log in hidden?").</summary>
    private readonly DispatcherTimer _collapse;

    private Head _head = new();
    private Style _st = new();
    private readonly List<Item> _items = [];
    private int _want;             // items the current menu's head said are coming
    private bool _complete;        // every item has come
    private int _sel;
    private bool _waiting;         // picked: the board is answering
    private bool _active;          // the caller did something since the last message
    private string _bbs = "", _clock = "";
    private int _node, _minutes = 0xFFFF;
    private string? _headerPath;
    private int _headerW, _headerH;
    private DateTime _shownAt;
    private Dialog? _dialog;       // up over the menu until the board's next Dialog, Menu, Show or Hide
    private string _toast = "";    // MU_S_TOAST: in the status bar's place until _toastUntil (someone logged on...)
    private BitmapImage? _backdrop; // MU_S_BACKDROP: the screen's background art, behind the menu
    private string? _backdropPath;
    private int _bdScreenCols, _bdScreenRows, _bdCols, _bdRows;
    private uint _toastFg, _toastBg;
    private DateTime _toastUntil;
    private bool _dialogKeyed;     // its key has gone to the board

    // The news screen (MU_MF_NEWS): shown once its News head and every item have come
    private bool _isNews;
    private readonly List<NewsItem> _news = [];
    private int _newsWant = -1;    // items the News head said are coming; -1: no head yet
    private readonly uint[] _nc = new uint[(int)Nc.Count];
    private string _earlier = "", _foot = "";
    private readonly List<NewsStat[]> _stats = [];
    private List<NewsRun> _newsRuns = [];
    private double _newsLaidW = -1, _newsLaidU, _newsH;   // what the runs were laid out for, and their height
    private double _scroll, _scrollTo, _scrollMax, _viewH;   // DIPs
    private bool _newsLinks;       // MU_NEWS_LINKS: web addresses are links
    private readonly List<(Rect Box, string Url)> _linkHits = [];   // the links drawn this frame
    private Point _mouse = new(-1, -1);

    // Pages and lists (MU_MF_PAGE, MU_MF_LIST; Rainwire docs/MENU_GFX.md "Pages and lists"): shown once every line or
    // row has come, in the box's place
    private sealed class LRow
    {
        public byte Flags, Indent;
        public string Mark = "", Sub = "";
        public Span[][] Cols = [];
        public double Y, H;    // its place from the top of the rows, and its height
    }
    private bool _isPage, _isList;
    private readonly uint[] _pc = new uint[(int)Pc.Count], _lc = new uint[(int)Lc.Count];
    private Span[] _pageHdr = [];
    private readonly List<Span[]> _lines = [];
    private int _linesWant = -1, _rowsWant = -1, _lsel, _lstart;
    private readonly List<LRow> _rows = [];
    private (int W, string Title)[] _lcols = [];
    private string _lempty = "", _lfooter = "", _lkeys = "", _ledge = "";
    private byte _lflags;
    private bool _listSnap;        // a list just came: its first layout jumps to the selection, no smooth scroll
    private readonly List<(Rect Box, int Row)> _rowHits = [];   // the rows drawn this frame

    // A form (MU_MF_FORM, both bits; Rainwire docs/MENU_GFX.md "Forms"): edited here, every value sent back once when
    // it ends (FormDone)
    private sealed class FField
    {
        public byte Flags;
        public int Max;              // characters; 0 no limit (MU_MAX_VALUE bytes)
        public string Label = "", Value = "", Help = "", SubmitIf = "";
        public string[] Choices = [];
        public int Cur;              // the caret, a char index into Value
        public bool Choice => (Flags & FfChoice) != 0;
        public bool Secret => (Flags & FfSecret) != 0;
    }
    private bool _isForm;
    private readonly List<FField> _fields = [];
    private int _fieldsWant = -1, _fact, _formSeq;
    private string _fhint = "", _ferr = "";
    private readonly uint[] _fc = new uint[(int)Fc.Count];
    private DateTime _caretAt;
    private readonly List<(Rect Box, int Field, int Choice, double TextX)> _fieldHits = [];   // drawn this frame

    // A picture screen (MuSMenu.screen MU_SCR_PICTURE; Rainwire docs/MENU_GFX.md "Charts"): tabs, lines above, the
    // chart drawn here from its numbers, notes; every key goes to the board
    private sealed class Chart
    {
        public byte Kind;
        public int Every;
        public double Max, Value;
        public string Unit = "";
        public string[] Labels = [], RowL = [], ColL = [];
        public List<(Color Color, string Name, double[] V)> Series = [];
        public double[] Heat = [];
        public double V(int s, int i) => s < Series.Count && i < Series[s].V.Length ? Series[s].V[i] : 0;
        public double Total(int i) { double t = 0; for (int s = 0; s < Series.Count; s++) t += V(s, i); return t; }
    }
    private bool _isPic, _hasChart;
    private Chart? _chart;
    private string[] _tabs = [];
    private int _tab;
    private Span[][] _heads = [], _notes = [];
    private readonly uint[] _xc = new uint[(int)Xc.Count];
    private readonly List<(Rect Box, int Tab)> _tabHits = [];
    private BitmapImage? _picImage;   // a picture screen's image (MU_PIC_IMAGE), in the chart's place
    private string? _picImagePath;
    private bool _picSmooth;

    public RainwireMenu()
    {
        Visibility = Visibility.Collapsed;
        // The menu takes the keyboard focus while it's up, so the terminal (which sends keys only while it has the
        // focus, TerminalCanvas) doesn't, and keys turn into typed text the menu reads (HandleText)
        Focusable = true;
        FocusVisualStyle = null;
        _surface = new Surface(this);
        _header = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        _overlay = new Overlay(this) { IsHitTestVisible = false };   // clicks go to the surface (OnClick)
        Children.Add(_surface);
        Children.Add(_header);
        Children.Add(_overlay);
        Children.Add(_dim);   // over everything: the menu, the header, the dialog
        _anim = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        _collapse = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _collapse.Tick += (_, _) => { _collapse.Stop(); if (!IsUp) Visibility = Visibility.Collapsed; };
        _anim.Tick += (_, _) =>
        {
            _surface.InvalidateVisual();
            if (_wire != null || _wx != null || _gadgets.Count > 0) _overlay.InvalidateVisual();   // the news panel scrolls, the buttons light
        };
        _rainTick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(150) };
        _rainTick.Tick += (_, _) => RainStep();
        _ping = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _ping.Tick += (_, _) => Reply(_active ? "Ping;active=1" : "Ping");
        SizeChanged += (_, _) => Redraw();
    }

    // ================================================================
    // Messages from the board
    // ================================================================

    /// <summary>
    /// One queued Rainwire:UI message, as native/ui_bridge.c hands it over: "Verb[;b64=...][;path=...]". UI thread.
    /// </summary>
    public void Handle(string msg)
    {
        string verb = msg;
        string? b64 = null, path = null;
        int semi = msg.IndexOf(';');
        if (semi >= 0)
        {
            verb = msg[..semi];
            string rest = msg[(semi + 1)..];
            int p = rest.IndexOf("path=", StringComparison.Ordinal);
            if (p >= 0 && (p == 0 || rest[p - 1] == ';'))
            {
                path = rest[(p + 5)..];
                rest = rest[..Math.Max(0, p - 1)];
            }
            foreach (var f in rest.Split(';'))
                if (f.StartsWith("b64=", StringComparison.Ordinal))
                    b64 = f[4..];
        }
        byte[]? packet = null;
        if (b64 != null)
        {
            try { packet = Convert.FromBase64String(b64); }
            catch (FormatException) { return; }
        }
        try
        {
            switch (verb)
            {
                case "Hello": if (packet != null) OnHello(packet); break;
                case "Tick": if (packet != null) OnTick(packet); break;
                case "Style": if (packet != null) OnStyle(packet); break;
                case "Menu": if (packet != null) OnMenu(packet, path); break;
                case "Items": if (packet != null) OnItems(packet); break;
                case "News": if (packet != null) OnNews(packet); break;
                case "Page": if (packet != null) OnPage(packet); break;
                case "PageLines": if (packet != null) OnPageLines(packet); break;
                case "List": if (packet != null) OnList(packet); break;
                case "ListItems": if (packet != null) OnListItems(packet); break;
                case "Form": if (packet != null) OnForm(packet); break;
                case "Picture": if (packet != null) OnPicture(packet, path); break;
                case "Chart": if (packet != null) OnChart(packet); break;
                case "FormFields": if (packet != null) OnFormFields(packet); break;
                case "NewsItems": if (packet != null) OnNewsItems(packet); break;
                case "Dialog": if (packet != null) OnDialog(packet); break;
                case "Toast": if (packet != null) OnToast(packet); break;
                case "Backdrop": if (packet != null) OnBackdrop(packet, path); break;
                case "Scene": if (packet != null) OnScene(packet); break;
                case "SceneBlocks": if (packet != null) OnSceneBlocks(packet); break;
                case "SceneCells": if (packet != null) OnSceneCells(packet); break;
                case "SceneImage": if (packet != null) OnSceneImage(packet, path); break;
                case "ScenePatch": if (packet != null) OnScenePatch(packet); break;
                case "Wire": if (packet != null) OnWire(packet); break;
                case "WirePic": if (packet != null) OnWirePic(packet, path); break;
                case "Weather": if (packet != null) OnWeather(packet); break;
                case "Gadget": if (packet != null) OnGadget(packet); break;
                case "SceneAsset": if (packet != null) OnSceneAsset(packet, path); break;   // scenes v2 (RainwireSceneV2.cs)
                case "Clipboard": case "Open": case "Sound": case "SceneToast": HandleV2(verb, msg); break;
                case "GadgetScene": case "GadgetBlocks": case "GadgetCells": case "GadgetImage": case "GadgetPatch":
                case "GadgetDraw":
                    if (packet != null) OnGadgetPart(verb, packet, path);
                    break;
                case "SceneDraw": if (packet != null) OnSceneDraw(packet); break;         // scenes v6 (RainwireSceneV6.cs)
                case "GadgetPlace": if (packet != null) OnGadgetPlace(packet); break;     // the gadget engine (RainwireGadgets.cs)
                case "GadgetState": if (packet != null) OnGadgetState(packet); break;
                case "Show": Show(); break;
                case "Hide": Hide(); break;
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
        {
            Debug.WriteLine($"RainwireMenu: a bad {verb}: {ex.Message}");   // a short packet: ignored, as the module does
        }
    }

    /// <summary>The call ended: down, and everything forgotten.</summary>
    public void Reset()
    {
        if (_dragRow != null) SceneDragEnd();   // a row's drag out: the capture goes with the screen
        Hide(now: true);
        _items.Clear();
        _complete = false;
        _isNews = false;
        _news.Clear();
        _stats.Clear();
        _newsRuns = [];
        _isPage = _isList = _isForm = _isPic = _isScene = false;
        _scene = _scenePrev = null;
        _sceneImages.Clear();
        _cellFont = null;
        _cellFontTried = false;
        _chart = null;
        _picImage = null;
        _picImagePath = null;
        _fields.Clear();
        _lines.Clear();
        _rows.Clear();
        _bbs = _clock = _toast = "";
        _st = new Style();
        _dim.Fill = new SolidColorBrush(Color.FromArgb((byte)(255 * Dim), 0, 0, 0));
        _backdrop = null;
        _backdropPath = null;
        _dialog = null;
        WireReset();
        _wireKeep = null;
        WidgetsForget();
        _assets.Clear();   // scenes v2: the call's pictures
        SetHeader(null);
    }

    private static int U16(byte[] b, int o) => b[o] | b[o + 1] << 8;
    private static uint U32(byte[] b, int o) => (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24);
    private static string Str(byte[] b, ref int o, int n)
    {
        n = Math.Min(n, b.Length - o);
        string s = Encoding.UTF8.GetString(b, o, Math.Max(n, 0));
        o += Math.Max(n, 0);
        return s;
    }

    private void OnHello(byte[] p)
    {
        int o = 4;
        _minutes = U16(p, o + 2);
        int colours = U16(p, o + 4), bbsLen = p[o + 6];
        _node = p[o + 7];
        o += 8 + 4 * colours;
        _bbs = Str(p, ref o, bbsLen);
    }

    private void OnTick(byte[] p)
    {
        _minutes = U16(p, 4);
        int o = 8;
        _clock = Str(p, ref o, p[6]);
        if (IsUp) Redraw();
    }

    /// <summary>MU_S_STYLE, before every Menu head (the news's too): back to the defaults, then each key it has
    /// (numbers in tenths), clamped as the Menu module clamps them; ids from a newer Rainwire are skipped.</summary>
    private void OnStyle(byte[] p)
    {
        var st = new Style();
        int count = p[5];
        for (int i = 0, o = 8; i < count && o + 4 <= p.Length; i++, o += 4)
        {
            int v = (short)U16(p, o + 2);
            double f = v / 10.0;
            switch (p[o])
            {
                case StBoxValign: st.Valign = Math.Clamp(v, 0, 3); break;
                case StBoxX: st.X = Math.Clamp(f, -50, 50); break;
                case StBoxY: st.Y = Math.Clamp(f, -50, 50); break;
                case StBoxWidth: st.Width = Math.Clamp(f, 0, 100); break;
                case StBoxRadius: st.Radius = Math.Clamp(f, 0, 24); break;
                case StBoxBorder: st.Border = Math.Clamp(f, 0, 4); break;
                case StBoxPadding: st.Padding = Math.Clamp(f, 4, 40); break;
                case StBoxOpacity: st.Opacity = Math.Clamp(f, 30, 100); break;
                case StBoxShadow: st.Shadow = Math.Clamp(v, 0, 2); break;
                case StBoxTitle: st.Title = Math.Clamp(v, 0, 2); break;
                case StRowsFont: st.Font = Math.Clamp(v, 0, 1); break;
                case StRowsSize: st.Size = Math.Clamp(f, 12, 28); break;
                case StRowsHeight: st.Height = Math.Clamp(f, 18, 48); break;
                case StRowsGap: st.Gap = Math.Clamp(f, 0, 12); break;
                case StRowsKey: st.Key = Math.Clamp(v, 0, 4); break;
                case StSelectShape: st.Sel = Math.Clamp(v, 0, 3); break;
                case StSelectMarker: st.Marker = v != 0; break;
                case StSelectRadius: st.SelRadius = Math.Clamp(f, 0, 16); break;
                case StHeaderFit: st.Fit = Math.Clamp(v, 0, 2); break;
                case StHelp: st.Help = v != 0; break;
                case StStatus: st.Status = v != 0; break;
                case StDim: st.Dim = Math.Clamp(f, 0, 30); break;
                case StFade: st.Fade = Math.Clamp(f, 0, 600); break;
                case StHover: st.Hover = v != 0; break;
            }
        }
        _st = st;
        _dim.Fill = new SolidColorBrush(Color.FromArgb((byte)(255 * _st.Dim / 100), 0, 0, 0));
        Redraw();
    }

    private void OnMenu(byte[] p, string? path)
    {
        if (_dragRow != null) SceneDragEnd();   // a new screen mid-drag: no capture or drag state left behind
        int o = 4;
        var h = new Head
        {
            Selected = U16(p, o), Count = U16(p, o + 2), Layout = p[o + 6], Columns = p[o + 7], Position = p[o + 8],
            Flags = p[o + 9], Width = U16(p, o + 10), TileCols = p[o + 12], TileRows = p[o + 13], HdrRows = p[o + 15],
            ScreenRows = p[o + 80], Screen = p[o + 81],
        };
        int titleLen = p[o + 4], colors = p[o + 14];
        o += 84;
        for (int i = 0; i < colors; i++, o += 4)
            if (i < (int)Mc.Count) h.Colors[i] = U32(p, o) & 0xFFFFFF;
        h.Title = Str(p, ref o, titleLen);
        _head = h;
        _dialog = null;
        WireReset();   // a news panel comes with the menu that has one (Wire, before Show)
        _items.Clear();
        _want = Math.Min(h.Count, MaxItems);
        // a scene (MU_SCR_SCENE, 1.1.6; RainwireScene.cs): its Scene head and blocks come next; a pop-up scene
        // (SF_OVER) is drawn over the scene before it, so that one is kept until the head says
        bool scene = h.Screen == ScrScene;
        _scenePrev = scene && _isScene && _complete ? _scene : null;
        _scene = null;
        _isScene = scene;
        _isNews = !scene && (h.Flags & MfNews) != 0;
        _isPic = h.Screen == ScrPicture;   // checked first: a screen the flags don't name
        if (_isPic) { _hasChart = false; _chart = null; _picImage = null; }
        _isForm = !_isPic && !scene && (h.Flags & (MfPage | MfList)) == (MfPage | MfList);   // both bits: a form, before page and list
        _isPage = !_isForm && (h.Flags & MfPage) != 0;
        _isList = !_isForm && (h.Flags & MfList) != 0;
        if (_isForm) _fieldsWant = -1;  // its Form head
        if (_isNews) _newsWant = -1;   // its News head comes next
        if (_isPage) _linesWant = -1;  // its Page head
        if (_isList) _rowsWant = -1;   // its List head
        _complete = _want == 0 && !_isNews && !_isPage && !_isList && !_isForm && !_isPic && !_isScene;   // those wait for their own packets
        SetHeader(path);
    }

    /// <summary>The news screen's head (MU_S_NEWS): its colors, "Earlier", the foot, the stats rows.</summary>
    private void OnNews(byte[] p)
    {
        int o = 4, items = U16(p, o), colors = p[o + 2], earlierLen = p[o + 3], footLen = p[o + 4], rows = p[o + 5];
        o += 8;
        for (int i = 0; i < colors; i++, o += 4)
            if (i < (int)Nc.Count) _nc[i] = U32(p, o) & 0xFFFFFF;
        _newsLinks = (U16(p, 10) & NewsLinks) != 0;
        _earlier = Str(p, ref o, earlierLen);
        _foot = Str(p, ref o, footLen);
        _stats.Clear();
        for (int r = 0; r < rows && r < 4 && o < p.Length; r++)
        {
            int parts = p[o++];
            var row = new List<NewsStat>();
            for (int k = 0; k < parts && o + 4 <= p.Length; k++)
            {
                byte flags = p[o];
                int vl = p[o + 1], ll = p[o + 2];
                o += 4;
                string v = Str(p, ref o, vl), l = Str(p, ref o, ll);
                if (k < 8) row.Add(new NewsStat((flags & NsLabelFirst) != 0, v, l));
            }
            _stats.Add([.. row]);
        }
        _news.Clear();
        _newsWant = Math.Min(items, MaxNews);
        if (_isNews && _newsWant == 0) NewsReady();
    }

    /// <summary>News items (MU_S_NEWS_ITEMS), in order: each its date, title spans and text spans.</summary>
    private void OnNewsItems(byte[] p)
    {
        int first = U16(p, 4), count = U16(p, 6), o = 8;
        if (_newsWant < 0 || first != _news.Count) return;   // out of order: a stale screen's
        for (int i = 0; i < count && _news.Count < _newsWant; i++)
        {
            int dl = p[o], nt = p[o + 1], nx = U16(p, o + 2);
            o += 4;
            string date = Str(p, ref o, dl);
            var title = ReadSpans(p, ref o, nt);
            _news.Add(new NewsItem(date, title, ReadSpans(p, ref o, nx)));
        }
        if (_isNews && _news.Count >= _newsWant) NewsReady();
    }

    /// <summary>A page's head (MU_S_PAGE): its colors and the header line.</summary>
    private void OnPage(byte[] p)
    {
        int o = 4, lines = U16(p, o), colors = p[o + 2], hdrSpans = p[o + 3];
        o += 8;
        for (int i = 0; i < colors; i++, o += 4)
            if (i < (int)Pc.Count) _pc[i] = U32(p, o) & 0xFFFFFF;
        _pageHdr = ReadSpans(p, ref o, hdrSpans);
        _lines.Clear();
        _linesWant = Math.Min(lines, MaxPage);
        if (_isPage && _linesWant == 0) NewsReady();
    }

    /// <summary>A page's lines (MU_S_PAGE_LINES), in order: each u8 spans, then the spans.</summary>
    private void OnPageLines(byte[] p)
    {
        int first = U16(p, 4), count = U16(p, 6), o = 8;
        if (_linesWant < 0 || first != _lines.Count) return;
        for (int i = 0; i < count && _lines.Count < _linesWant && o < p.Length; i++)
        {
            int n = p[o++];
            _lines.Add(ReadSpans(p, ref o, n));
        }
        if (_isPage && _lines.Count >= _linesWant) NewsReady();
    }

    /// <summary>A list's head (MU_S_LIST): rows to come, the one selected, the columns, colors, the texts on its
    /// borders and under it.</summary>
    private void OnList(byte[] p)
    {
        int o = 4, items = U16(p, o), cols = p[o + 4], colors = p[o + 5];
        _lstart = U16(p, o + 2);
        _lflags = p[o + 6];
        int emptyLen = p[o + 7], footerLen = p[o + 8], keysLen = p[o + 9], edgeLen = p[o + 10];
        o += 12;
        for (int i = 0; i < colors; i++, o += 4)
            if (i < (int)Lc.Count) _lc[i] = U32(p, o) & 0xFFFFFF;
        var lc = new List<(int, string)>();
        for (int c = 0; c < cols && o + 2 <= p.Length; c++)
        {
            int width = p[o], tl = p[o + 1];
            o += 2;
            string t = Str(p, ref o, tl);
            if (c < 16) lc.Add((width, t));
        }
        _lcols = [.. lc];
        _lempty = Str(p, ref o, emptyLen);
        _lfooter = Str(p, ref o, footerLen);
        _lkeys = Str(p, ref o, keysLen);
        _ledge = Str(p, ref o, edgeLen);
        _rows.Clear();
        _rowsWant = Math.Min(items, MaxList);
        if (_isList && _rowsWant == 0) ListReady();
    }

    /// <summary>A list's rows (MU_S_LIST_ITEMS), in order: MuListItem, mark, sub, each column's spans.</summary>
    private void OnListItems(byte[] p)
    {
        int first = U16(p, 4), count = U16(p, 6), o = 8;
        if (_rowsWant < 0 || first != _rows.Count) return;
        for (int i = 0; i < count && _rows.Count < _rowsWant && o + 8 <= p.Length; i++)
        {
            var r = new LRow { Flags = p[o], Indent = p[o + 1] };
            int markLen = p[o + 2], subLen = p[o + 3], cols = p[o + 4];
            o += 8;
            r.Mark = Str(p, ref o, markLen);
            r.Sub = Str(p, ref o, subLen);
            r.Cols = new Span[cols][];
            for (int c = 0; c < cols; c++)
            {
                int n = o < p.Length ? p[o++] : 0;
                r.Cols[c] = ReadSpans(p, ref o, n);
            }
            _rows.Add(r);
        }
        if (_isList && _rows.Count >= _rowsWant) ListReady();
    }

    private Span[] ReadLine(byte[] p, ref int o) => o < p.Length ? ReadSpans(p, ref o, p[o++]) : [];

    /// <summary>A picture screen's head (MU_S_PICTURE): colors, tabs, the lines above the chart and the notes; with
    /// MU_PIC_IMAGE, the image (path) in the chart's place: Rainwire's ANSI Studio, the art made cell for cell (drawn
    /// by whole pixels) or the picture it came from (MU_PICF_SMOOTH), the tabs its keys as buttons.</summary>
    private void OnPicture(byte[] p, string? path)
    {
        int o = 4, tabs = p[o], heads = p[o + 2], notes = p[o + 3], colors = p[o + 4];
        _tab = p[o + 1];
        _hasChart = p[o + 5] == PicChart;
        _picSmooth = (p[o + 6] & PicfSmooth) != 0;
        _picImage = p[o + 5] == PicImage && path != null ? LoadPicImage(path) : null;
        o += 8;
        for (int i = 0; i < colors; i++, o += 4)
            if (i < (int)Xc.Count) _xc[i] = U32(p, o) & 0xFFFFFF;
        var t = new List<string>();
        for (int i = 0; i < tabs && o < p.Length; i++)
        {
            int l = p[o++];
            string s = Str(p, ref o, l);
            if (t.Count < 16) t.Add(s);
        }
        _tabs = [.. t];
        _heads = Enumerable.Range(0, Math.Min(heads, 16)).Select(_ => ReadLine(p, ref o)).ToArray();
        _notes = Enumerable.Range(0, Math.Min(notes, 16)).Select(_ => ReadLine(p, ref o)).ToArray();
        _chart = null;
        if (_isPic && !_hasChart) NewsReady();
    }

    /// <summary>A picture screen's image from the picture cache (kept while it's the same file).</summary>
    private BitmapImage? LoadPicImage(string path)
    {
        if (path == _picImagePath && _picImage != null) return _picImage;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(Path.GetFullPath(path));
            bitmap.EndInit();
            bitmap.Freeze();
            _picImagePath = path;
            return bitmap;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"RainwireMenu: picture {path}: {ex.Message}");
            _picImagePath = null;
            return null;
        }
    }

    private static double F32(byte[] p, int o)
    {
        float f = BitConverter.ToSingle(p, o);
        return float.IsFinite(f) ? f : 0;
    }

    /// <summary>A chart's data (MU_S_CHART): drawn here at this window's size.</summary>
    private void OnChart(byte[] p)
    {
        var c = new Chart { Kind = p[4], Every = p[10] };
        int series = p[5], labels = U16(p, 6), hr = p[8], hc = p[9], unitLen = p[11];
        c.Max = F32(p, 12);
        c.Value = F32(p, 16);
        int o = 20;
        c.Unit = Str(p, ref o, unitLen);
        string[] Strings(int n, ref int at)
        {
            var l = new List<string>();
            for (int i = 0; i < n && at < p.Length; i++) { int len = p[at++]; l.Add(Str(p, ref at, len)); }
            return [.. l];
        }
        c.Labels = Strings(labels, ref o);
        for (int s = 0; s < series && s < 8 && o + 8 <= p.Length; s++)
        {
            uint col = U32(p, o) & 0xFFFFFF;
            int nl = p[o + 4];
            o += 8;
            string name = Str(p, ref o, nl);
            var v = new double[c.Labels.Length];
            for (int i = 0; i < v.Length && o + 4 <= p.Length; i++, o += 4) v[i] = F32(p, o);
            c.Series.Add((C(col), name, v));
        }
        c.RowL = Strings(hr, ref o);
        c.ColL = Strings(hc, ref o);
        c.Heat = new double[c.RowL.Length * c.ColL.Length];
        for (int i = 0; i < c.Heat.Length && o + 4 <= p.Length; i++, o += 4) c.Heat[i] = F32(p, o);
        _chart = c;
        if (_isPic) NewsReady();
    }

    /// <summary>A form's head (MU_S_FORM): fields to come, the active one, its colors, hint and error.</summary>
    private void OnForm(byte[] p)
    {
        int o = 4, fields = p[o], colors = p[o + 2], hintLen = p[o + 3], errorLen = p[o + 4];
        _fact = p[o + 1];
        o += 8;
        for (int i = 0; i < colors; i++, o += 4)
            if (i < (int)Fc.Count) _fc[i] = U32(p, o) & 0xFFFFFF;
        _fhint = Str(p, ref o, hintLen);
        _ferr = Str(p, ref o, errorLen);
        _fields.Clear();
        _fieldHits.Clear();   // the last form's, until this one is drawn
        _fieldsWant = Math.Min(fields, MaxFields);
        if (_isForm && _fieldsWant == 0) NewsReady();
    }

    /// <summary>A form's fields (MU_S_FORM_FIELDS), in order: MuFormField, label, value, help, submitIf, choices.</summary>
    private void OnFormFields(byte[] p)
    {
        int first = U16(p, 4), count = U16(p, 6), o = 8;
        if (_fieldsWant < 0 || first != _fields.Count) return;
        for (int i = 0; i < count && _fields.Count < _fieldsWant && o + 12 <= p.Length; i++)
        {
            var f = new FField { Flags = p[o], Max = U16(p, o + 2) };
            int labelLen = p[o + 1], valueLen = U16(p, o + 4), cursor = U16(p, o + 6), helpLen = p[o + 8],
                submitLen = p[o + 9], choices = p[o + 10];
            o += 12;
            f.Label = Str(p, ref o, labelLen);
            f.Value = Str(p, ref o, valueLen);
            f.Help = Str(p, ref o, helpLen);
            f.SubmitIf = Str(p, ref o, submitLen);
            var cs = new List<string>();
            for (int c = 0; c < choices && o < p.Length; c++)
            {
                int l = p[o++];
                string t = Str(p, ref o, l);
                if (cs.Count < 32) cs.Add(t);
            }
            f.Choices = [.. cs];
            // the caret: cursor characters (code points) back from the end
            int at = f.Value.Length;
            for (int k = 0; k < cursor && at > 0; k++)
            {
                at--;
                if (at > 0 && char.IsLowSurrogate(f.Value[at]) && char.IsHighSurrogate(f.Value[at - 1])) at--;
            }
            f.Cur = at;
            _fields.Add(f);
        }
        if (_isForm && _fields.Count >= _fieldsWant)
        {
            _fact = Math.Clamp(_fact, 0, Math.Max(_fields.Count - 1, 0));
            _caretAt = DateTime.UtcNow;
            NewsReady();
        }
    }

    private bool RowOk(int i) => i >= 0 && i < _rows.Count && (_rows[i].Flags & LiHeading) == 0;

    private void ListReady()
    {
        _lsel = _lstart < _rows.Count ? _lstart : 0;
        while (_lsel < _rows.Count - 1 && !RowOk(_lsel)) _lsel++;
        NewsReady();
        _listSnap = true;
    }

    private void NewsReady()
    {
        _complete = true;
        _newsLaidW = -1;
        _scroll = _scrollTo = 0;
        if (IsUp) Redraw();
    }

    private void OnItems(byte[] p)
    {
        int first = U16(p, 4), count = U16(p, 6), o = 8;
        if (first != _items.Count) return;   // out of order: a stale menu's
        for (int i = 0; i < count && _items.Count < _want; i++)
        {
            var it = new Item { Key = (int)U32(p, o), KeyFg = U32(p, o + 4), KeyBg = U32(p, o + 8), Flags = p[o + 12] };
            int spans = p[o + 13], tagLen = p[o + 14], helpLen = p[o + 15];
            o += 16;
            it.Spans = ReadSpans(p, ref o, spans);
            it.Tag = Str(p, ref o, tagLen);
            it.Help = Str(p, ref o, helpLen);
            _items.Add(it);
        }
        if (_items.Count >= _want)
        {
            _complete = true;
            _sel = Math.Clamp(_head.Selected, 0, Math.Max(0, _items.Count - 1));
            while (_sel < _items.Count - 1 && !_items[_sel].Selectable) _sel++;
        }
    }

    private static Span[] ReadSpans(byte[] p, ref int o, int spans)
    {
        var list = new Span[spans];
        for (int k = 0; k < spans; k++)
        {
            uint fg = U32(p, o), bg = U32(p, o + 4);
            byte fx = p[o + 8];
            int len = p[o + 9];
            o += 10;
            list[k] = new Span(fg, bg, fx, Str(p, ref o, len));
        }
        return list;
    }

    /// <summary>A dialog over the menu (Rainwire's Quote of the day): drawn until the board sends the menu again; the
    /// key or click that closes it goes back as Key.</summary>
    private void OnDialog(byte[] p)
    {
        if (!IsUp)
        {
            Reply("Closed;error=no menu");   // the board only sends one over a menu that is up
            return;
        }
        int o = 4, titleLen = p[o + 1], footLen = p[o + 2], lines = Math.Min((int)p[o + 3], MaxLines);
        uint bg = U32(p, o + 4) & 0xFFFFFF, border = U32(p, o + 8) & 0xFFFFFF, fg = U32(p, o + 12) & 0xFFFFFF,
             footFg = U32(p, o + 16) & 0xFFFFFF;
        o += 20;
        string title = Str(p, ref o, titleLen), foot = Str(p, ref o, footLen);
        var ls = new Span[lines][];
        for (int i = 0; i < lines; i++)
        {
            int spans = p[o++];
            ls[i] = ReadSpans(p, ref o, spans);
        }
        _dialog = new Dialog(title, foot, bg, border, fg, footFg, ls);
        _dialogKeyed = false;
        Redraw();
    }

    /// <summary>A line in the status bar's place for 8 s (MU_TOAST_MS), as the text screen's yellow toast: someone
    /// logged on or off, a message waiting.</summary>
    /// <summary>The screen's background art (art.background), sent with every menu: the caller's screen, the art's
    /// cells (0: none) and its picture (path, from hdr=). Drawn as the text screen places it (DrawBackdrop).</summary>
    private void OnBackdrop(byte[] p, string? path)
    {
        _bdScreenCols = p[4];
        _bdScreenRows = p[5];
        _bdCols = p[6];
        _bdRows = p[7];
        if (_bdCols == 0 || _bdRows == 0 || path == null)
        {
            _backdrop = null;
            _backdropPath = null;
        }
        else if (path != _backdropPath)
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(Path.GetFullPath(path));
                bitmap.EndInit();
                bitmap.Freeze();
                _backdrop = bitmap;
                _backdropPath = path;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RainwireMenu: backdrop {path}: {ex.Message}");
                _backdrop = null;
                _backdropPath = null;
            }
        }
        Redraw();
    }

    /// <summary>The background art over the terminal picture: from its top, centered across the screen's columns,
    /// cols x rows cells (already cut above the status row), as Rainwire's text screen draws it.</summary>
    private void DrawBackdrop(DrawingContext dc, double w, double h)
    {
        if (_backdrop == null || _bdScreenCols <= 0 || _bdScreenRows <= 0) return;
        var pic = PictureRect?.Invoke() is Rect r && r.Width > 0 && r.Height > 0 ? r : new Rect(0, 0, w, h);
        double cw = pic.Width / _bdScreenCols, ch = pic.Height / _bdScreenRows;
        int x0 = Math.Max((_bdScreenCols - _bdCols) / 2, 0);
        dc.DrawImage(_backdrop, new Rect(pic.X + x0 * cw, pic.Y, _bdCols * cw, _bdRows * ch));
    }

    private void OnToast(byte[] p)
    {
        int o = 4;
        _toastFg = U32(p, o) & 0xFFFFFF;
        _toastBg = U32(p, o + 4) & 0xFFFFFF;
        int len = p[o + 8];
        o += 12;
        _toast = Str(p, ref o, len);
        _toastUntil = DateTime.UtcNow.AddMilliseconds(8000);
        Redraw();
    }

    private void DialogKey(string reply)
    {
        if (_dialogKeyed) return;
        _dialogKeyed = true;
        Reply(reply);
        Redraw();
    }

    private void SetHeader(string? path)
    {
        if (path == _headerPath) return;
        _headerPath = path;
        ImageBehavior.SetAnimatedSource(_header, null);
        _header.Source = null;
        _headerW = _headerH = 0;
        if (path == null) return;
        try
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) { _headerPath = null; return; }
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;   // the board may store the file again
            bitmap.UriSource = new Uri(full);
            bitmap.EndInit();
            bool gif = Path.GetExtension(full).Equals(".gif", StringComparison.OrdinalIgnoreCase);
            // Pixel art (the board's GIFs, and the VGA PNGs it makes from ANSI headers) stays crisp when enlarged
            _headerPixelArt = gif || bitmap.PixelWidth <= 1280 && IsVgaPng(full);
            ScaleHeader();
            if (gif)
            {
                ImageBehavior.SetRepeatBehavior(_header, System.Windows.Media.Animation.RepeatBehavior.Forever);
                ImageBehavior.SetAnimatedSource(_header, bitmap);
            }
            else
            {
                _header.Source = bitmap;
            }
            _headerW = bitmap.PixelWidth;
            _headerH = bitmap.PixelHeight;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"RainwireMenu: header {path}: {ex.Message}");
            _headerPath = null;
        }
    }

    /// <summary>Pixel art crisp (nearest-neighbor) unless TERMinator's Font smoothing is on, as the terminal picture is
    /// scaled; any other picture smooth.</summary>
    private void ScaleHeader()
    {
        RenderOptions.SetBitmapScalingMode(_header, _headerPixelArt && !_smoothPixels
            ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        // the background art is ANSI drawn in the VGA font: pixel art, as the header
        RenderOptions.SetBitmapScalingMode(_surface, _smoothPixels ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
        _surface.InvalidateVisual();
    }

    /// <summary>A header Rainwire drew from ANSI art: 8x16 cells, so whole multiples of 8 by 16.</summary>
    private static bool IsVgaPng(string path) => Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase)
                                                 && Path.GetFileName(path).StartsWith("rw-", StringComparison.Ordinal);

    private void Show()
    {
        if (!_complete) return;
        bool was = IsUp;
        IsUp = true;
        GadgetMovesFlush();   // version 6: gadgets the caller moved in the tray while the menu was down
        TrayUpdate();
        _waiting = false;
        _dialog = null;
        _collapse.Stop();
        Visibility = Visibility.Visible;
        if (!was)
        {
            _ping.Start();
            _anim.Start();
            _rainTick.Start();
        }
        _lastInput = DateTime.UtcNow;
        _shownAt = DateTime.UtcNow;
        Redraw();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (IsUp) Keyboard.Focus(this); });
        Reply("Shown");
    }

    private void Hide(bool now = false)
    {
        if (!IsUp) return;
        IsUp = false;
        _waiting = false;
        _dialog = null;
        _gWide.Clear();   // the menu gives way to a screen or a door (News, Weather...): the gadgets come back at their normal width
        if (now)
            Visibility = Visibility.Collapsed;
        else
            _collapse.Start();   // keys and focus go back now; the picture once the terminal has repainted
        _ping.Stop();
        _anim.Stop();
        _rainTick.Stop();
        _gFocus = null;
        TrayUpdate();   // version 6: tray gadgets show on the status bar while no menu is up
        Hidden?.Invoke();
    }

    /// <summary>Sends s; anything but Shown also tells the board about the caller's activity, so it starts over.</summary>
    private void Reply(string s)
    {
        if (_trayQuiet) return;   // a tray gadget drawn while no menu is up: the board may be in a door
        if (_gTag != null)   // from a scene gadget (RainwireWidgets.cs): it says which, g=<name>, after the verb
        {
            int i = s.IndexOf(';');
            s = i < 0 ? s + ";g=" + _gTag : s[..i] + ";g=" + _gTag + s[i..];
        }
        if (s != "Shown")
            _active = false;
        Send?.Invoke(s);
    }

    // ================================================================
    // Input (MainWindow routes the keyboard here while the menu is up)
    // ================================================================

    private bool Selectable(int i) => i >= 0 && i < _items.Count && _items[i].Selectable && _items[i].Box.Width > 0;

    private void Pick(int index, int key)
    {
        if (_waiting || !_complete) return;
        _waiting = true;
        Reply(index >= 0 ? $"Pick;i={index}" : $"Pick;key={key}");
        Redraw();
    }

    private void Step(int d)
    {
        for (int i = _sel + d; i >= 0 && i < _items.Count; i += d)
            if (Selectable(i)) { _sel = i; return; }
    }

    /// <summary>The nearest item that way: Left/Right to the next column, Up/Down (a grid) to the next row of tiles.</summary>
    private void Move2D(int dc, int dr)
    {
        if (!Selectable(_sel)) { Step(1); return; }
        var cur = _items[_sel].Box;
        int best = -1;
        double bestD = double.MaxValue;
        for (int i = 0; i < _items.Count; i++)
        {
            if (!Selectable(i) || i == _sel) continue;
            var b = _items[i].Box;
            double dx = b.X + b.Width / 2 - (cur.X + cur.Width / 2), dy = b.Y + b.Height / 2 - (cur.Y + cur.Height / 2);
            if (dc != 0 && (dc > 0 ? dx <= 1 : dx >= -1)) continue;
            if (dr != 0 && (dr > 0 ? dy <= 1 : dy >= -1)) continue;
            double d = dc != 0 ? Math.Abs(dx) + 3 * Math.Abs(dy) : Math.Abs(dy) + 3 * Math.Abs(dx);
            if (d < bestD) { bestD = d; best = i; }
        }
        if (best >= 0) _sel = best;
    }

    /// <summary>A key while the menu is up; true when the menu used it (arrows, Enter, Esc...). Any other key is left
    /// alone so it becomes typed text (HandleText): the item's hotkey.</summary>
    public bool HandleKey(Key key)
    {
        if (!IsUp) return false;
        _active = true;
        _lastInput = DateTime.UtcNow;
        if (_dialog == null && !_isScene && _gFocus != null && GadgetKey(key)) return true;   // version 6: a gadget has the keys
        if (_dialog != null)
        {
            // as the text dialog: any key closes it; letters, digits and Space come as text (HandleText)
            switch (key)
            {
                case Key.Return: DialogKey("Key;key=13"); return true;
                case Key.Escape: DialogKey("Key;key=27"); return true;
                case Key.Back: DialogKey("Key;key=8"); return true;
                case Key.Tab: DialogKey("Key;key=9"); return true;
                case Key.Up: case Key.Down: case Key.Left: case Key.Right: case Key.Home: case Key.End:
                case Key.PageUp: case Key.PageDown:
                    DialogKey("Key;key=13"); return true;
                default: return false;
            }
        }
        if (_isScene) return SceneKey(key);   // RainwireScene.cs
        if (_isPic)   // every key goes to the board (it moves tabs, ranges and pages itself); Esc is Back
        {
            var mods = Keyboard.Modifiers;
            bool alt = (mods & ModifierKeys.Alt) != 0, ctrl = (mods & ModifierKeys.Control) != 0;
            switch (key)
            {
                case Key.Escape: NewsBack(); break;
                case Key.Left: ListKey(VkLeft, alt, false, 0); break;
                case Key.Right: ListKey(VkRight, alt, false, 0); break;
                case Key.Up: ListKey(VkUp, alt, false, 0); break;
                case Key.Down: ListKey(VkDown, alt, false, 0); break;
                case Key.PageUp: ListKey(VkPgUp, false, false, 0); break;
                case Key.PageDown: ListKey(VkPgDn, false, false, 0); break;
                case Key.Home: ListKey(VkHome, false, false, 0); break;
                case Key.End: ListKey(VkEnd, false, false, 0); break;
                case Key.Return: ListKey(VkEnter, false, false, 0); break;
                case Key.Tab: ListKey(VkTab, false, false, 0); break;
                case Key.Delete: ListKey(VkDelete, false, false, 0); break;
                case Key.Back: ListKey(VkBackspace, false, false, 0); break;
                case Key.F1: ListKey(VkF1, false, false, 0); break;
                default:
                    if (ctrl && key >= Key.A && key <= Key.Z)
                    {
                        ListKey(VkChar, false, true, 'A' + (key - Key.A));
                        break;
                    }
                    return false;   // typed characters come as text (HandleText)
            }
            return true;
        }
        if (_isForm)
        {
            FormKey(key);   // the form owns the keyboard: typed characters come as text (HandleText)
            return key is Key.Left or Key.Right or Key.Home or Key.End or Key.Back or Key.Delete or Key.Tab
                       or Key.Up or Key.Down or Key.Return or Key.Escape
                   || (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        }
        if (_isPage)
        {
            double pl = PageLH;
            switch (key)
            {
                case Key.Up: NewsScroll(-pl); break;
                case Key.Down: NewsScroll(pl); break;
                case Key.PageUp: NewsScroll(-_viewH * 0.9); break;
                case Key.PageDown: case Key.Tab: NewsScroll(_viewH * 0.9); break;
                case Key.Home: _scrollTo = 0; break;
                case Key.End: _scrollTo = _scrollMax; break;
                case Key.Return: case Key.Escape: NewsBack(); break;
                default: return false;   // Space and Q come as text (HandleText)
            }
            Redraw();
            return true;
        }
        if (_isList)
        {
            var mods = Keyboard.Modifiers;
            bool alt = (mods & ModifierKeys.Alt) != 0, ctrl = (mods & ModifierKeys.Control) != 0;
            switch (key)
            {
                case Key.Up: if (alt) ListKey(VkUp, true, false, 0); else ListStep(-1); break;
                case Key.Down: if (alt) ListKey(VkDown, true, false, 0); else ListStep(1); break;
                case Key.PageUp: ListPage(-1); break;
                case Key.PageDown: ListPage(1); break;
                case Key.Home: _lsel = -1; ListStep(1); break;
                case Key.End: _lsel = _rows.Count; ListStep(-1); break;
                case Key.Return: if (RowOk(_lsel)) Pick(_lsel, 0); break;
                case Key.Escape: NewsBack(); break;
                case Key.Left: ListKey(VkLeft, alt, false, 0); break;
                case Key.Right: ListKey(VkRight, alt, false, 0); break;
                case Key.Tab: ListKey(VkTab, false, false, 0); break;
                case Key.Delete: ListKey(VkDelete, false, false, 0); break;
                case Key.Back: ListKey(VkBackspace, false, false, 0); break;
                case Key.F1: ListKey(VkF1, false, false, 0); break;
                default:
                    if (ctrl && key >= Key.A && key <= Key.Z)   // Ctrl+letter: as a key, not text
                    {
                        ListKey(VkChar, false, true, 'A' + (key - Key.A));
                        break;
                    }
                    return false;   // typed characters come as text (HandleText)
            }
            Redraw();
            return true;
        }
        if (_isNews)
        {
            double line = LineH(Ui, 13);
            switch (key)
            {
                case Key.Up: NewsScroll(-line); break;
                case Key.Down: NewsScroll(line); break;
                case Key.PageUp: NewsScroll(-_viewH * 0.9); break;
                case Key.PageDown: case Key.Tab: NewsScroll(_viewH * 0.9); break;
                case Key.Home: _scrollTo = 0; break;
                case Key.End: _scrollTo = _scrollMax; break;
                case Key.Return: case Key.Escape: NewsBack(); break;
                default: return false;   // Space and Q come as text (HandleText)
            }
            Redraw();
            return true;
        }
        bool grid = _head.Layout == LayoutGrid;
        switch (key)
        {
            case Key.Up: if (grid) Move2D(0, -1); else Step(-1); break;
            case Key.Down: if (grid) Move2D(0, 1); else Step(1); break;
            case Key.Tab: Step(1); break;
            case Key.Left: if (grid) Step(-1); else Move2D(-1, 0); break;
            case Key.Right: if (grid) Step(1); else Move2D(1, 0); break;
            case Key.Home: case Key.PageUp: _sel = -1; Step(1); break;
            case Key.End: case Key.PageDown: _sel = _items.Count; Step(-1); break;
            case Key.Return: if (Selectable(_sel)) Pick(_sel, 0); break;
            case Key.Escape:
                if (!_waiting && _complete) { _waiting = true; Reply("Back"); }
                break;
            default: return false;   // letters, digits and symbols come as text (HandleText)
        }
        Redraw();
        return true;
    }

    /// <summary>Typed text while the menu is up: each printable character picks its item (the board finds it).</summary>
    public void HandleText(string text)
    {
        if (!IsUp) return;
        _active = true;
        _lastInput = DateTime.UtcNow;
        if (_dialog != null)
        {
            foreach (var rune in text.EnumerateRunes())
                if (rune.Value >= 0x20 && rune.Value != 0x7F)
                {
                    DialogKey($"Key;key={rune.Value}");
                    return;
                }
            return;
        }
        if (_isScene)
        {
            SceneText(text);
            return;
        }
        if (GadgetText(text)) return;   // version 6: a gadget has the keys
        if (_isForm)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) return;   // Ctrl+V went as a key
            foreach (var rune in text.EnumerateRunes()) FormTyped(rune);
            Redraw();
            return;
        }
        if (_isList || _isPic)   // any typed character goes to the screen (an action key), Space too
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) return;   // Ctrl+letter went as a key
            foreach (var rune in text.EnumerateRunes())
                if (rune.Value >= 0x20 && rune.Value != 0x7F)
                {
                    ListKey(VkChar, false, false, rune.Value);
                    return;
                }
            return;
        }
        if (_isNews || _isPage)   // as the text screen: Space or Q go on
        {
            if (text.Contains(' ') || text.Contains('q') || text.Contains('Q')) NewsBack();
            return;
        }
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value > 0x20 && rune.Value != 0x7F)
            {
                Pick(-1, rune.Value);
                return;
            }
    }

    private int HitItem(Point p)
    {
        for (int i = 0; i < _items.Count; i++)
            if (Selectable(i) && _items[i].Box.Contains(p))
                return i;
        return -1;
    }

    private void OnMove(Point p)
    {
        _lastInput = DateTime.UtcNow;
        _mouse = p;
        if (SceneDrag6(p) || GadgetDragMove(p)) return;   // version 6: a scroll bar, divider, slider or gadget being dragged
        if (_isScene)
        {
            SceneMove(p);
            return;
        }
        if (WireMove(p)) return;   // over the news panel beside the header
        if (!_st.Hover && !_isNews) return;   // hover = false: the pointer doesn't select
        if (_isPic) { Redraw(); return; }   // hover lights a slot or a tab and shows the tooltip
        if (_isPage || _isForm) return;
        if (_isList)
        {
            if (_waiting || _dialog != null) return;
            int row = RowAt(p);
            if (row >= 0 && row != _lsel)
            {
                _lsel = row;
                _active = true;
                Redraw();
            }
            return;
        }
        if (_isNews)
        {
            _surface.Cursor = _dialog == null && LinkAt(p) != null ? Cursors.Hand : null;
            return;
        }
        if (_waiting || _dialog != null) return;
        int i = HitItem(p);
        if (i >= 0 && i != _sel)
        {
            _sel = i;
            _active = true;
            Redraw();
        }
    }

    private void OnClick(Point p)
    {
        if (!IsUp) return;   // going down (Hide's short wait): nothing to pick
        _active = true;
        _lastInput = DateTime.UtcNow;
        if (_dialog != null)
        {
            DialogKey("Key;click=1");
            return;
        }
        if (_isScene)
        {
            SceneClick(p);
            return;
        }
        if (WireClick(p)) return;   // a story in the news panel
        if (_isNews)
        {
            if (LinkAt(p) is string url) OpenLink(url);   // a link opens; anywhere else goes on
            else NewsBack();
            return;
        }
        if (_isPage)
        {
            NewsBack();
            return;
        }
        if (_isForm)
        {
            FormClick(p);
            return;
        }
        if (_isPic)   // a click on a tab opens it
        {
            foreach (var (box, tab) in _tabHits)
                if (box.Contains(p) && tab != _tab) { Pick(tab, 0); break; }
            return;
        }
        if (_isList)   // a click selects a row; a click on the selected one opens it
        {
            int row = RowAt(p);
            if (row >= 0 && row == _lsel) Pick(row, 0);
            else if (row >= 0) { _lsel = row; Redraw(); }
            return;
        }
        int i = HitItem(p);
        if (i >= 0)
        {
            _sel = i;
            Pick(i, 0);
        }
    }

    private void OnWheel(int delta)
    {
        if (!IsUp) return;
        _active = true;
        _lastInput = DateTime.UtcNow;
        if (_dialog != null) return;
        if (_isScene)
        {
            SceneWheel(delta);
            return;
        }
        if (WireWheel(delta)) return;   // over the news panel: its stories
        if (_isForm || _isPic) return;
        if (_isNews || _isPage) NewsScroll(delta > 0 ? -60 * _u : 60 * _u);
        else if (_isList) ListStep(delta > 0 ? -1 : 1);
        else Step(delta > 0 ? -1 : 1);
        Redraw();
    }

    // ---- a form's editing (menumod.c form_key, form_typed, form_click, form_enter, form_send) ----

    private static int ChoiceIndex(FField f) => Array.IndexOf(f.Choices, f.Value);

    private static void ChoiceSet(FField f, int c)
    {
        if (c < 0 || c >= f.Choices.Length) return;
        f.Value = f.Choices[c];
        f.Cur = f.Value.Length;
    }

    private static int RuneCount(string s) => s.EnumerateRunes().Count();

    /// <summary>Inserts text at the caret, as far as max characters and MU_MAX_VALUE bytes allow.</summary>
    private static void Insert(FField f, string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value < 0x20 || rune.Value == 0x7F) continue;
            if (f.Max > 0 && RuneCount(f.Value) >= f.Max) return;
            string r = rune.ToString();
            if (Encoding.UTF8.GetByteCount(f.Value) + Encoding.UTF8.GetByteCount(r) > MaxValue) return;
            f.Value = f.Value.Insert(f.Cur, r);
            f.Cur += r.Length;
        }
    }

    private static int PrevStop(string s, int at) =>
        at <= 0 ? 0 : at >= 2 && char.IsLowSurrogate(s[at - 1]) && char.IsHighSurrogate(s[at - 2]) ? at - 2 : at - 1;

    private static int NextStop(string s, int at) =>
        at >= s.Length ? s.Length : at + 1 < s.Length && char.IsHighSurrogate(s[at]) && char.IsLowSurrogate(s[at + 1]) ? at + 2 : at + 1;

    private void FormNext(int d)
    {
        if (_fields.Count == 0) return;
        _fact = (_fact + d + _fields.Count) % _fields.Count;
        _caretAt = DateTime.UtcNow;
    }

    /// <summary>Enter: the next field, or on the last one (or a value matching its submitIf) the form is submitted.</summary>
    private void FormEnter()
    {
        if (_fact < 0 || _fact >= _fields.Count) return;   // a key before every field came
        var f = _fields[_fact];
        if (_fact == _fields.Count - 1 || f.SubmitIf.Length > 0 && string.Equals(f.Value.Trim(' '), f.SubmitIf, StringComparison.OrdinalIgnoreCase))
            FormSend(FormSubmit);
        else
            FormNext(1);
    }

    /// <summary>The form ends: MU_C_FORM (the whole packet, its MuHeader first) with every value, as FormDone.</summary>
    private void FormSend(byte action)
    {
        if (_waiting || !_complete) return;
        var b = new List<byte> { CForm, 0, (byte)_formSeq, (byte)(_formSeq >> 8), action, (byte)_fact, 0, 0 };
        _formSeq++;
        int n = 0;
        foreach (var f in _fields)
        {
            var v = Encoding.UTF8.GetBytes(f.Value);
            if (b.Count + 2 + v.Length > MaxPacket - 16) break;
            b.Add((byte)v.Length);
            b.Add((byte)(v.Length >> 8));
            b.AddRange(v);
            n++;
        }
        b[6] = (byte)n;
        _waiting = true;
        Reply("FormDone;b64=" + Convert.ToBase64String(b.ToArray()));
        Redraw();
    }

    private void FormKey(Key key)
    {
        if (_fact < 0 || _fact >= _fields.Count || _waiting) return;
        var f = _fields[_fact];
        _caretAt = DateTime.UtcNow;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if (key == Key.V && !f.Choice && Clipboard.ContainsText())   // paste into the active field, to its max
            {
                try { Insert(f, Clipboard.GetText().Replace("\r", "").Replace('\n', ' ')); }
                catch (System.Runtime.InteropServices.COMException) { }   // the clipboard is busy: nothing pasted
            }
            Redraw();
            return;
        }
        switch (key)
        {
            case Key.Left:
                if (f.Choice) ChoiceSet(f, (ChoiceIndex(f) - 1 + f.Choices.Length) % Math.Max(f.Choices.Length, 1));
                else f.Cur = PrevStop(f.Value, f.Cur);
                break;
            case Key.Right:
                if (f.Choice) ChoiceSet(f, (ChoiceIndex(f) + 1) % Math.Max(f.Choices.Length, 1));
                else f.Cur = NextStop(f.Value, f.Cur);
                break;
            case Key.Home: if (!f.Choice) f.Cur = 0; break;
            case Key.End: if (!f.Choice) f.Cur = f.Value.Length; break;
            case Key.Back:
                if (!f.Choice && f.Cur > 0)
                {
                    int at = PrevStop(f.Value, f.Cur);
                    f.Value = f.Value.Remove(at, f.Cur - at);
                    f.Cur = at;
                }
                break;
            case Key.Delete:
                if (!f.Choice && f.Cur < f.Value.Length) f.Value = f.Value.Remove(f.Cur, NextStop(f.Value, f.Cur) - f.Cur);
                break;
            case Key.Tab: case Key.Down: FormNext(1); break;
            case Key.Up: FormNext(-1); break;
            case Key.Return: FormEnter(); break;
            case Key.Escape: FormSend(FormCancel); break;
            default: return;
        }
        Redraw();
    }

    private void FormTyped(Rune c)
    {
        if (_fact < 0 || _fact >= _fields.Count || _waiting) return;
        var f = _fields[_fact];
        _caretAt = DateTime.UtcNow;
        if (f.Choice)   // Space steps; a letter picks the choice it starts
        {
            if (f.Choices.Length == 0) return;
            if (c.Value == ' ') { ChoiceSet(f, (ChoiceIndex(f) + 1) % f.Choices.Length); return; }
            for (int k = 0; k < f.Choices.Length; k++)
                if (f.Choices[k].Length > 0 && char.ToLowerInvariant(f.Choices[k][0]) == char.ToLowerInvariant(c.ToString()[0]))
                    ChoiceSet(f, k);
            return;
        }
        Insert(f, c.ToString());
    }

    /// <summary>A click: a pill picks its choice; a field becomes active with the caret under the pointer.</summary>
    private void FormClick(Point p)
    {
        if (_waiting || !_complete) return;   // the fields still coming: the hits are the last form's
        foreach (var (box, field, choice, textX) in _fieldHits)
        {
            if (!box.Contains(p) || field >= _fields.Count) continue;
            _fact = field;
            _caretAt = DateTime.UtcNow;
            var f = _fields[field];
            if (choice >= 0) ChoiceSet(f, choice);
            else if (f.Secret) f.Cur = f.Value.Length;
            else
            {
                int best = f.Value.Length;
                for (int at = 0; at <= f.Value.Length; at = NextStop(f.Value, at))
                {
                    if (textX + TextW(f.Value[..at], Ui, 13) >= p.X) { best = at; break; }
                    if (at == f.Value.Length) break;
                }
                f.Cur = best;
            }
            Redraw();
            return;
        }
    }

    /// <summary>A list's moves: to the nearest row that isn't a heading that way.</summary>
    private void ListStep(int d)
    {
        for (int i = _lsel + d; i >= 0 && i < _rows.Count; i += d)
            if (RowOk(i)) { _lsel = i; return; }
    }

    private void ListPage(int d)
    {
        double target = RowOk(_lsel) ? _rows[_lsel].Y + d * _viewH * 0.9 : 0;
        int best = _lsel;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (!RowOk(i)) continue;
            if (d > 0 ? _rows[i].Y <= target : _rows[i].Y >= target) { best = i; if (d < 0) break; }
        }
        _lsel = best;
    }

    /// <summary>A key the list doesn't use itself: the screen acts on it (Key), with the selected row.</summary>
    private void ListKey(int vk, bool alt, bool ctrl, int cp)
    {
        if (_waiting || !_complete) return;
        _waiting = true;
        Reply($"Key;i={(_isPic ? 0 : Math.Max(_lsel, 0))};vk={vk};key={cp}" + (alt ? ";alt=1" : "") + (ctrl ? ";ctrl=1" : ""));
        Redraw();
    }

    private int RowAt(Point p)
    {
        foreach (var (box, row) in _rowHits)
            if (box.Contains(p) && RowOk(row)) return row;
        return -1;
    }

    /// <summary>The news is read: Rainwire goes on (the next menu replaces it).</summary>
    private void NewsBack()
    {
        if (_waiting || !_complete) return;
        _waiting = true;
        Reply("Back");
    }

    private void NewsScroll(double by) => _scrollTo = Math.Clamp(_scrollTo + by, 0, _scrollMax);

    // ================================================================
    // Drawing (the module's layout, menumod.c, in DIPs: one unit is the module's logical pixel at this window size)
    // ================================================================

    private sealed class Surface : FrameworkElement
    {
        private readonly RainwireMenu _m;
        // A click is a press and a release both on the surface. The release alone was taken as one, so a module that
        // closes on its press (Files' Leave) brought the menu back under the button and the release picked whatever
        // was there (sysop 2026-10-22: the news gadget opened the News door).
        private bool _left, _right;
        public Surface(RainwireMenu m)
        {
            _m = m;
            MouseMove += (_, e) => _m.OnMove(e.GetPosition(this));
            MouseLeftButtonDown += (_, e) =>
            {
                _left = true;
                var p = e.GetPosition(this);
                if (_m.Down6(p)) { _left = false; e.Handled = true; return; }   // version 6: a bar, divider, slider or gadget dragged
                if (_m._isScene) _m.SceneButtonDown(p);
            };
            MouseDown += (_, e) =>   // version 6: the middle button, and the mouse's back and forward buttons
            {
                switch (e.ChangedButton)
                {
                    case MouseButton.Middle: _m.OnMiddle(e.GetPosition(this)); e.Handled = true; break;
                    case MouseButton.XButton1: _m.OnNav(false); e.Handled = true; break;
                    case MouseButton.XButton2: _m.OnNav(true); e.Handled = true; break;
                }
            };
            MouseRightButtonDown += (_, _) => _right = true;
            MouseLeftButtonUp += (_, e) =>
            {
                if (_m._isScene && _m.SceneButtonUp()) _left = false;   // a row's drag ended: no click
                if (_m.Up6(e.GetPosition(this))) _left = false;          // version 6: a drag ended: no click
                if (_left) _m.OnClick(e.GetPosition(this));
                _left = false;
                e.Handled = true;
            };
            MouseWheel += (_, e) => { _m.OnWheel(e.Delta); e.Handled = true; };
            MouseRightButtonUp += (_, e) => { if (_right) _m.OnRightClick(e.GetPosition(this)); _right = false; e.Handled = true; };
            MouseLeave += (_, _) => _left = _right = false;
            IsVisibleChanged += (_, _) => _left = _right = false;
        }
        protected override void OnRender(DrawingContext dc)
        {
            try { _m.Draw(dc, ActualWidth, ActualHeight); }
            catch (Exception ex) { RainwireMenu.DrawFailed("menu", ex); }   // skip the frame; never take TERMinator down
        }
    }

    private static DateTime s_drawFailedAt;

    /// <summary>A drawing bug (a box sized negative while the window resizes, 2026-10-22): the frame is skipped and it's
    /// logged, at most once a second, instead of an unhandled exception closing TERMinator.</summary>
    private static void DrawFailed(string what, Exception ex)
    {
        if ((DateTime.UtcNow - s_drawFailedAt).TotalSeconds < 1) return;
        s_drawFailedAt = DateTime.UtcNow;
        System.Diagnostics.Debug.WriteLine($"RainwireMenu {what} draw failed: {ex}");
    }

    private sealed class Overlay : FrameworkElement
    {
        private readonly RainwireMenu _m;
        public Overlay(RainwireMenu m) => _m = m;
        protected override void OnRender(DrawingContext dc)
        {
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            try { DrawAll(dc); }
            catch (Exception ex) { RainwireMenu.DrawFailed("overlay", ex); }   // skip the frame; never take TERMinator down
        }

        private void DrawAll(DrawingContext dc)
        {
            if (!_m.SceneBleeds)   // a whole-window scene has no header for them; a dialog still shows over it
            {
                _m.DrawWire(dc);      // the news panel, over the header picture (RainwireWire.cs)
                _m.DrawWeather(dc);   // and the weather widget under it (RainwireWidgets.cs)
                _m.DrawGadgets(dc);   // and the scene gadgets (RainwireWidgets.cs)
            }
            if (_m._dialog != null) _m.DrawDialog(dc, _m._dialog, ActualWidth, ActualHeight);
        }
    }

    private static readonly FontFamily UiFamily = new("Segoe UI");
    private static readonly Typeface Ui = new(UiFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiBold = new(UiFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoBold = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    /// <summary>The rows' label font and size (rows.font, rows.size): any size, unlike the module's two.</summary>
    private Typeface LabelFace => _st.Font == 1 ? MonoBold : UiBold;
    private double LabelSize => _st.Size;
    private double StatusHs => _st.Status ? StatusH : 0;   // the status bar and help line, or their room for the box
    private double HelpHs => _st.Help ? HelpH : 0;
    private double KeyWs => _st.Key == 4 ? 0 : KeyW;     // rows.key = none: no key column
    private double P => _st.Padding;
    private byte Alpha => (byte)(255 * _st.Opacity / 100);

    /// <summary>The fade-in so far, 0..1 (fade ms; 0: none).</summary>
    private double FadeIn => _st.Fade <= 0 ? 1 : Math.Clamp((DateTime.UtcNow - _shownAt).TotalMilliseconds / _st.Fade, 0, 1);

    /// <summary>The room the title takes inside the box (box.title = inside), else 0.</summary>
    private double TitleInside => _st.Title == 1 && _head.Title.Length > 0 ? Text(_head.Title, UiBold, 17, Colors.White).Height + 10 * _u : 0;

    private const double StatusH = 26, HelpH = 28, KeyW = 30, Gap = 18, RowMax = 26, HdrGap = 26;

    private double _u = 1;        // DIPs per module logical pixel
    private double _rowH = RowMax;
    private Rect _box;
    private double _dpi = 1;

    private static Color C(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    private Color Mcol(Mc i) => C(_head.Colors[(int)i]);
    private static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }
    private static int Luma(Color c) => (int)(c.R * 0.299 + c.G * 0.587 + c.B * 0.114);
    private static Brush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private FormattedText Text(string s, Typeface face, double size, Color c) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size * _u, B(c), _dpi);

    /// <summary>Where to draw ft (face at size) so its capitals sit in the middle of a row: Segoe UI's line box has more
    /// room above the letters than below, so centering the box put the text low in the selection bar.</summary>
    private double MidY(FormattedText ft, Typeface face, double size, double top, double height) =>
        top + height / 2 + face.CapsHeight * size * _u / 2 - ft.Baseline;

    private double TextW(string s, Typeface face, double size) => Text(s, face, size, Colors.White).WidthIncludingTrailingWhitespace;

    private double LabelW(Item it) => it.Spans.Sum(s => TextW(s.Text, LabelFace, LabelSize));

    private double TagW(Item it) => it.Tag.Length > 0 ? TextW(it.Tag, Ui, 13) + 12 * _u : 0;

    /// <summary>The header's place: over the text screen's header rows (the picture's width, hdrRows/screenRows of
    /// its height), else full width in its own shape; at most 60% of the height.</summary>
    private Rect HeaderRect(double w, double h)
    {
        if (_headerPath == null || _headerW <= 0 || _st.Fit == 2) return Rect.Empty;   // header.fit = none
        var pic = PictureRect?.Invoke() is Rect r && r.Width > 0 && r.Height > 0 ? r : new Rect(0, 0, w, h);
        double rows = _head.HdrRows > 0 && _head.ScreenRows > 0 ? pic.Height * _head.HdrRows / _head.ScreenRows : 0;
        double hw = pic.Width, hh = rows > 0 && _st.Fit == 0 ? rows : _headerH * hw / _headerW;
        if (_st.Fit == 1 && rows > 0 && hh > rows)   // fit: its own shape, no taller than its rows (narrower, centered)
        {
            hw *= rows / hh;
            hh = rows;
        }
        if (hh > h * 0.6)
        {
            hw *= h * 0.6 / hh;
            hh = h * 0.6;
        }
        return new Rect(pic.X + (pic.Width - hw) / 2, pic.Y, hw, hh);
    }

    private void LayoutMenu(double w, double h, double top)
    {
        foreach (var it in _items) it.Box = Rect.Empty;
        double bottom = h - (StatusHs + HelpHs + 6) * _u;
        double room = bottom - top - (2 * P + 8) * _u;
        var vis = _items.Where(i => (i.Flags & IfColumn) == 0).ToList();
        int breaks = _items.Count(i => (i.Flags & IfColumn) != 0);
        if (_head.Layout == LayoutGrid)
        {
            LayoutTiles(w, h, top, vis);
            return;
        }
        var cols = new List<List<Item>> { new() };
        if (breaks > 0)
        {
            foreach (var it in _items)
            {
                if ((it.Flags & IfColumn) != 0) { if (cols[^1].Count > 0 && cols.Count < 8) cols.Add([]); continue; }
                cols[^1].Add(it);
            }
        }
        else
        {
            int want = _head.Layout == LayoutColumns ? (_head.Columns is >= 2 and <= 4 ? _head.Columns : 2) : 1;
            int fits = Math.Max(1, (int)(room / (22 * _u)));
            while (want < 8 && (vis.Count + want - 1) / want > fits) want++;
            int per = Math.Max(1, (vis.Count + want - 1) / want);
            cols = vis.Chunk(per).Select(c => c.ToList()).ToList();
            if (cols.Count == 0) cols.Add([]);
        }
        foreach (var c in cols)   // a blank separator at the top of a column takes no row
            while (c.Count > 0 && (c[0].Flags & IfSeparator) != 0 && c[0].Spans.Length == 0)
                c.RemoveAt(0);
        int rows = Math.Max(1, cols.Max(c => c.Count));
        double gapY = _st.Gap * _u;   // rows.gap: a row and the gap under it, shrunk when the menu must fit
        double pitchMax = (_st.Height + _st.Gap) * _u;   // rows.height 18 or 19 with a small gap: under the 20 floor
        double pitch = Math.Clamp(room / rows, Math.Min(20 * _u, pitchMax), pitchMax);
        _rowH = pitch > gapY + 14 * _u ? pitch - gapY : pitch;
        var cw = cols.Select(c => Math.Max(120 * _u, c.Count == 0 ? 0 : c.Max(it => (KeyWs + 12 + 16) * _u + LabelW(it) + TagW(it)))).ToArray();
        double total = cw.Sum(), want2 = total + Gap * _u * (cols.Count - 1) + 2 * P * _u;
        if (_head.Width > 0)
        {
            double set = (_head.Width >= 80 ? w : w * _head.Width / 80.0) - 20 * _u;
            want2 = Math.Max(want2, set);
        }
        if (_st.Width > 0) want2 = Math.Max(want2, w * _st.Width / 100);   // box.width, % of the window
        if (_head.Title.Length > 0 && _st.Title == 0)   // a title on the top border fits on it, 18 in from either corner
            want2 = Math.Max(want2, Text(_head.Title, UiBold, 17, Mcol(Mc.PanelTitle)).Width + 36 * _u);
        want2 = Math.Min(want2, w - 20 * _u);
        double extra = (want2 - 2 * P * _u - Gap * _u * (cols.Count - 1) - total) / cols.Count;
        double head = TitleInside;
        double bh = rows * (_rowH + gapY) - gapY + 2 * P * _u + head;
        double bx = _head.Position == PosLeft ? 10 * _u : _head.Position == PosRight ? w - want2 - 10 * _u : (w - want2) / 2;
        _box = new Rect(bx, top + 6 * _u, want2, bh);
        double x = _box.X + P * _u;
        for (int c = 0; c < cols.Count; c++)
        {
            cw[c] += extra;
            for (int k = 0; k < cols[c].Count; k++)
                cols[c][k].Box = new Rect(x, _box.Y + P * _u + head + k * (_rowH + gapY), Math.Max(cw[c], 1), _rowH);
            x += cw[c] + Gap * _u;
        }
        PlaceBox(w, h, top);
    }

    private void LayoutTiles(double w, double h, double top, List<Item> vis)
    {
        double tw = (_head.TileCols > 0 ? _head.TileCols : 18) * 9 * _u, th = (_head.TileRows > 0 ? _head.TileRows : 5) * 13 * _u;
        double gap = 10 * _u;
        int across = Math.Max(1, (int)((w - (2 * P + 40) * _u) / (tw + gap)));
        double y = 0;
        int c = 0, maxc = 1;
        var placed = new List<(Item it, Rect r)>();
        foreach (var it in vis)
        {
            if ((it.Flags & IfSeparator) != 0)
            {
                if (c > 0) { y += th + gap; c = 0; }
                if (it.Spans.Length > 0) { placed.Add((it, new Rect(0, y, 1, 24 * _u))); y += 28 * _u; }
                continue;
            }
            if (c >= across) { y += th + gap; c = 0; }
            placed.Add((it, new Rect(c * (tw + gap), y, tw, th)));
            maxc = Math.Max(maxc, ++c);
        }
        if (c > 0) y += th + gap;
        double bw = maxc * (tw + gap) - gap + 2 * P * _u, head = TitleInside;
        double bx = _head.Position == PosLeft ? 10 * _u : _head.Position == PosRight ? w - bw - 10 * _u : (w - bw) / 2;
        _box = new Rect(bx, top + 6 * _u, bw, Math.Max(y - gap, 0) + 2 * P * _u + head);
        foreach (var (it, r) in placed)
            it.Box = new Rect(_box.X + P * _u + r.X, _box.Y + P * _u + head + r.Y,
                              (it.Flags & IfSeparator) != 0 ? bw - 2 * P * _u : r.Width, r.Height);
        // a grid stays where it starts unless the sysop places it (as before the style)
        if (_st.Valign != 0 || _st.X != 0 || _st.Y != 0) PlaceBox(w, h, top);
    }

    /// <summary>Centered in the room between the header and the help line (the whole height with no header), as the
    /// module does: low under a tall header, in the middle under a small logo.</summary>
    private void PlaceBox(double w, double h, double top)
    {
        double bottom = h - (StatusHs + HelpHs + 4) * _u, y = _box.Y, status = StatusHs * _u;
        switch (_st.Valign)   // box.valign; auto as before: centered in the room, never higher than it starts
        {
            case 1: y = top; break;
            case 2: y = Math.Max((h - status - _box.Height) / 2, top); break;
            case 3: y = Math.Max(bottom - _box.Height, top); break;
            default: y = Math.Max(top + (bottom - top - _box.Height) / 2, y); break;
        }
        y += h * _st.Y / 100;   // box.x, box.y: the sysop's nudge, never off the window
        double x = _box.X + w * _st.X / 100;
        if (_st.Valign != 0 || _st.X != 0 || _st.Y != 0)   // kept inside the window only once the sysop places it
        {
            x = Math.Clamp(x, 4 * _u, Math.Max(w - _box.Width - 4 * _u, 4 * _u));
            y = Math.Clamp(y, 4 * _u, Math.Max(h - status - _box.Height - 4 * _u, 4 * _u));
        }
        double dx = x - _box.X, dy = y - _box.Y;
        if (dx == 0 && dy == 0) return;
        _box.Offset(dx, dy);
        foreach (var it in _items)
            if (!it.Box.IsEmpty) it.Box = new Rect(it.Box.X + dx, it.Box.Y + dy, it.Box.Width, it.Box.Height);
    }

    /// <summary>A panel in the sysop's box style (box.radius, border, opacity, shadow): the menu's box and the news
    /// panel (its corners box.radius * 8 / 6: 8 at the default, as before).</summary>
    private void Panel(DrawingContext dc, Rect r, Color bg, Color border, double radiusScale = 1)
    {
        double rad = _st.Radius * radiusScale * _u;
        byte a = Alpha;
        if ((_head.Flags & MfShadow) != 0 && _st.Shadow != 2)
        {
            var sh = Mcol(Mc.PanelShadow);
            if (_st.Shadow == 1)   // hard
                dc.DrawRoundedRectangle(B(Color.FromArgb(220, sh.R, sh.G, sh.B)), null, new Rect(r.X + 4 * _u, r.Y + 4 * _u, r.Width, r.Height), rad, rad);
            else                   // soft
                dc.DrawRoundedRectangle(B(Color.FromArgb((byte)(90 * a / 255), sh.R, sh.G, sh.B)), null,
                                        new Rect(r.X + 6 * _u, r.Y + 6 * _u, r.Width, r.Height), rad, rad);
        }
        Pen? pen = null;
        if (_st.Border > 0)
        {
            pen = new Pen(B(border), _st.Border * _u);
            pen.Freeze();
        }
        dc.DrawRoundedRectangle(B(WithA(bg, a)), pen, r, rad, rad);
    }

    private void Draw(DrawingContext dc, double w, double h)
    {
        if (w <= 0 || h <= 0) return;
        _dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        _gArea = R(0, 0, w, Math.Max(h - StatusHs * Math.Max(h / 620.0, 0.75), 0));   // version 6: floating gadgets' room
        // a module's screen as a scene (SF_BLEED) is the module's size: never under a device pixel to its logical pixel
        // (gfx.h set_display), so a window under 620 pixels tall lays out as the module does
        _u = SceneBleeds ? Math.Max(h / 620.0, 1.0 / Math.Max(_dpi, 0.5)) : Math.Max(h / 620.0, 0.75);
        dc.DrawRectangle(B(Mcol(Mc.Bg)), null, new Rect(0, 0, w, h));
        DrawBackdrop(dc, w, h);
        if ((_head.Flags & MfRain) != 0) DrawRain(dc, w, h);
        var hr = SceneBleeds ? Rect.Empty : WireLayout(HeaderRect(w, h));   // the news panel, if this menu has one, goes over the header's right
        if (hr.IsEmpty)
        {
            _header.Visibility = Visibility.Collapsed;
        }
        else
        {
            _header.Visibility = Visibility.Visible;
            _header.Width = hr.Width;
            _header.Height = hr.Height;
            _header.Margin = new Thickness(hr.X, hr.Y, 0, 0);
        }
        double top = (hr.IsEmpty ? 0 : hr.Bottom) + HdrGap * _u;
        if (_complete && _isScene)
        {
            DrawScene(dc, w, h, hr.IsEmpty ? 0 : hr.Bottom);
        }
        else if (_complete && _isNews)
        {
            DrawNews(dc, w, h, hr.IsEmpty ? 0 : hr.Bottom);
        }
        else if (_complete && _isPic)
        {
            DrawPicture(dc, w, h, hr.IsEmpty ? 0 : hr.Bottom);
        }
        else if (_complete && _isForm)
        {
            DrawForm(dc, w, h, hr.IsEmpty ? 0 : hr.Bottom);
        }
        else if (_complete && _isPage)
        {
            DrawPage(dc, w, h, hr.IsEmpty ? 0 : hr.Bottom);
        }
        else if (_complete && _isList)
        {
            DrawList(dc, w, h, hr.IsEmpty ? 0 : hr.Bottom);
        }
        else if (_complete)
        {
            LayoutMenu(w, h, top);
            DrawBox(dc);
            for (int i = 0; i < _items.Count; i++) DrawItem(dc, i);
            double fade = FadeIn;
            if (fade < 1)
                dc.DrawRectangle(B(Color.FromArgb((byte)(255 * (1 - fade)), Mcol(Mc.MenuBg).R, Mcol(Mc.MenuBg).G, Mcol(Mc.MenuBg).B)),
                                 null, _box);
            if (_st.Help) DrawHelp(dc, w, h);
        }
        if (_st.Status && !SceneBleeds) DrawStatus(dc, w, h);
    }

    private void Redraw()
    {
        _surface.InvalidateVisual();
        _overlay.InvalidateVisual();
    }

    /// <summary>The dialog over the dimmed menu, centered: the title on its top border, the lines, the foot at the
    /// bottom right (render's dialog, look.go, in the module's units).</summary>
    private void DrawDialog(DrawingContext dc, Dialog d, double w, double h)
    {
        dc.DrawRectangle(B(Color.FromArgb(110, 0, 0, 0)), null, new Rect(0, 0, w, h));
        const double size = 16;
        double lineH = 24 * _u, padX = 28 * _u, padY = 22 * _u;
        double tw = d.Lines.Length == 0 ? 0 : d.Lines.Max(l => l.Sum(s => TextW(s.Text, Ui, size)));
        var foot = Text(d.Foot, Ui, 13, C(d.FootFg));
        var title = Text(d.Title, UiBold, 17, Mcol(Mc.PanelTitle));
        double bw = Math.Min(Math.Max(Math.Max(tw, foot.Width), title.Width + 40 * _u) + 2 * padX, w - 24 * _u);
        double bh = Math.Min(d.Lines.Length * lineH + 2 * padY + foot.Height + 8 * _u, h - 24 * _u);
        var box = new Rect((w - bw) / 2, (h - bh) / 2, bw, bh);
        double r = _st.Radius * _u;   // the sysop's box style: radius, border, opacity
        if ((_head.Flags & MfShadow) != 0)
        {
            var sh = Mcol(Mc.PanelShadow);
            dc.DrawRoundedRectangle(B(Color.FromArgb(90, sh.R, sh.G, sh.B)), null,
                                    new Rect(box.X + 6 * _u, box.Y + 6 * _u, box.Width, box.Height), r, r);
        }
        Pen? pen = null;
        if (_st.Border > 0)
        {
            pen = new Pen(B(C(d.Border)), _st.Border * _u);
            pen.Freeze();
        }
        dc.DrawRoundedRectangle(B(WithA(C(d.Bg), Alpha)), pen, box, r, r);
        if (d.Title.Length > 0)
        {
            double tx = box.X + 18 * _u;
            if (_st.Border > 0)
                dc.DrawRectangle(B(WithA(C(d.Bg), Alpha)), null, new Rect(tx - 8 * _u, box.Y - 2 * _u, title.Width + 16 * _u, 4 * _u));
            dc.DrawText(title, new Point(tx, box.Y - title.Height / 2));
        }
        dc.PushClip(new RectangleGeometry(new Rect(box.X + padX, box.Y + padY, box.Width - 2 * padX, box.Height - 2 * padY)));
        double y = box.Y + padY;
        foreach (var line in d.Lines)
        {
            double x = box.X + padX;
            foreach (var s in line)
            {
                double sw = TextW(s.Text, Ui, size);
                if (s.Bg != None) dc.DrawRectangle(B(C(s.Bg)), null, new Rect(x, y + 2 * _u, sw, lineH - 4 * _u));
                var ft = Text(s.Text, Ui, size, s.Fg != None ? C(s.Fg) : C(d.Fg));
                dc.DrawText(ft, new Point(x, y + (lineH - ft.Height) / 2));
                x += sw;
            }
            y += lineH;
        }
        dc.Pop();
        if (!_dialogKeyed)
            dc.DrawText(foot, new Point(box.Right - padX - foot.Width, box.Bottom - padY / 2 - foot.Height));
    }

    // ---- the rain (Rainwire render/look.go: the "rain" background, on the text screen's grid) ----

    private sealed class Drop { public int X, Y, N; public bool Slow; }
    private readonly List<Drop> _drops = [];
    private int _dropRows, _rainTicks;
    private DateTime _lastInput;
    private const int RainCols = 80;
    private static readonly TimeSpan RainFor = TimeSpan.FromSeconds(30);   // as the text screen's animation

    private static uint Hash(int a, int b)
    {
        uint v = (uint)a * 2654435761 ^ (uint)b * 40503;
        v ^= v >> 13;
        v *= 0x5bd1e995;
        return v ^ v >> 15;
    }

    private int RainRows => _head.ScreenRows > 0 ? _head.ScreenRows : 25;

    /// <summary>The streaks, placed as the text screen places them (a column in six, its start and length from it).</summary>
    private void RainSeed()
    {
        _drops.Clear();
        int h = _dropRows = RainRows;
        for (int x = 2; x < RainCols - 2; x++)
        {
            uint hx = Hash(x, 7);
            if (hx % 6 != 0) continue;
            _drops.Add(new Drop { X = x, Y = 1 + (int)(hx / 6 % (uint)Math.Max(h - 4, 1)), N = 2 + (int)(hx / 37 % 4), Slow = (hx & 0x100) != 0 });
        }
    }

    /// <summary>One row down every 150 ms (slow streaks every other tick); still after 30 s without a key or the mouse.</summary>
    private void RainStep()
    {
        if (!IsUp || (_head.Flags & MfRain) == 0 || DateTime.UtcNow - _lastInput > RainFor) return;
        if (_dropRows != RainRows || _drops.Count == 0) RainSeed();
        int h = RainRows;
        _rainTicks++;
        foreach (var d in _drops)
        {
            if (d.Slow && _rainTicks % 2 == 0) continue;
            if (++d.Y >= h - 1)
            {
                uint r = Hash(d.X, _rainTicks);
                d.N = 2 + (int)(r % 4);
                d.Y = 1 - d.N - (int)(r / 4 % (uint)Math.Max(h / 2, 1));
            }
        }
        _surface.InvalidateVisual();
    }

    /// <summary>Each streak: its tail faint, its body brighter, its head (dashed, as the text's ╎) brightest; the
    /// header and the box draw over it.</summary>
    private void DrawRain(DrawingContext dc, double w, double h)
    {
        if (_dropRows != RainRows || _drops.Count == 0) RainSeed();
        var pic = PictureRect?.Invoke() is Rect r && r.Width > 0 && r.Height > 0 ? r : new Rect(0, 0, w, h);
        int rows = RainRows;
        double cw = pic.Width / RainCols, ch = pic.Height / rows, lw = Math.Max(1, cw * 0.14);
        Brush head = B(Mcol(Mc.RainHead)), body = B(Mcol(Mc.RainBody)), tail = B(Mcol(Mc.RainTail));
        foreach (var d in _drops)
            for (int i = 0; i < d.N; i++)
            {
                int y = d.Y + i;
                if (y < 1 || y >= rows - 1) continue;
                double x = pic.X + (d.X + 0.5) * cw - lw / 2, top = pic.Y + y * ch;
                if (i == d.N - 1)
                {
                    dc.DrawRectangle(head, null, new Rect(x, top + ch * 0.08, lw, ch * 0.34));
                    dc.DrawRectangle(head, null, new Rect(x, top + ch * 0.58, lw, ch * 0.34));
                }
                else
                {
                    dc.DrawRectangle(i == 0 ? tail : body, null, new Rect(x, top, lw, ch));
                }
            }
    }

    private void DrawBox(DrawingContext dc)
    {
        Panel(dc, _box, Mcol(Mc.MenuBg), Mcol(Mc.MenuBorder));
        var cut = B(WithA(Mcol(Mc.MenuBg), Alpha));   // the border cut under the title and "Esc Back"
        double bh = Math.Max(4, 4 + (_st.Border - 1.5)) * _u;
        if (_head.Title.Length > 0 && _st.Title == 0)   // box.title = border: on the top border
        {
            var t = Text(_head.Title, UiBold, 17, Mcol(Mc.PanelTitle));
            double tx = _box.X + 18 * _u;
            if (_st.Border > 0) dc.DrawRectangle(cut, null, new Rect(tx - 8 * _u, _box.Y - bh / 2, t.Width + 16 * _u, bh));
            dc.DrawText(t, new Point(tx, _box.Y - t.Height / 2));
        }
        else if (_head.Title.Length > 0 && _st.Title == 1)   // inside: a heading over the items
        {
            var t = Text(_head.Title, UiBold, 17, Mcol(Mc.PanelTitle));
            dc.DrawText(t, new Point(_box.X + (P + 4) * _u, _box.Y + (P - 2) * _u));
        }
        if ((_head.Flags & MfRoot) == 0)
        {
            var t = Text("Esc Back", Ui, 13, Mcol(Mc.Dim));
            double tx = _box.Right - t.Width - 18 * _u;
            if (_st.Border > 0) dc.DrawRectangle(cut, null, new Rect(tx - 6 * _u, _box.Bottom - bh / 2, t.Width + 12 * _u, bh));
            dc.DrawText(t, new Point(tx, _box.Bottom - t.Height / 2));
        }
    }

    private double Now => Environment.TickCount64;

    /// <summary>A label in its spans' colors from x, cut at maxW. On the selection a span keeps its own color only when
    /// it reads there.</summary>
    private void DrawLabel(DrawingContext dc, Item it, double x, Rect row, double maxW, bool sel, Color selBg)
    {
        Color baseC = sel ? Mcol(Mc.SelFg) : (it.Flags & IfSeparator) != 0 ? Mcol(Mc.MenuTag) : Mcol(Mc.MenuLabel);
        Color under = sel ? selBg : Mcol(Mc.MenuBg);
        dc.PushClip(new RectangleGeometry(new Rect(x, row.Y, Math.Max(maxW, 0), row.Height)));
        double x0 = x;
        foreach (var s in it.Spans)
        {
            if (x >= x0 + maxW) break;
            Color fg = baseC;
            if (s.Fg != None)
            {
                fg = C(s.Fg);
                if (sel && Math.Abs(Luma(fg) - Luma(selBg)) < 60) fg = baseC;
            }
            double sw = TextW(s.Text, LabelFace, LabelSize);
            if (!sel && s.Bg != None && !(s.Fx == FxBlink && (long)(Now / 500) % 2 == 1))
                dc.DrawRectangle(B(C(s.Bg)), null, new Rect(x, row.Y + 3 * _u, sw, row.Height - 6 * _u));
            if (s.Fx == FxPulse)
            {
                double t = 0.5 + 0.5 * Math.Sin(Now / 1000.0 * 3.6);
                fg = Mix(Mix(fg, under, 0.5), fg, t);
            }
            if (s.Fx == FxShimmer)
            {
                double pos = (Now / 1400.0 % 1.8) * (sw + 60 * _u) - 30 * _u, cx = x;
                foreach (var rune in s.Text.EnumerateRunes())
                {
                    string ch = rune.ToString();
                    double cw = TextW(ch, LabelFace, LabelSize);
                    double glint = 1 - Math.Clamp(Math.Abs(cx + cw / 2 - x - pos) / (24 * _u), 0, 1);
                    var ft = Text(ch, LabelFace, LabelSize, Mix(fg, Colors.White, glint * 0.85));
                    dc.DrawText(ft, new Point(cx, MidY(ft, LabelFace, LabelSize, row.Y, row.Height)));
                    cx += cw;
                }
            }
            else
            {
                var ft = Text(s.Text, LabelFace, LabelSize, fg);
                dc.DrawText(ft, new Point(x, MidY(ft, LabelFace, LabelSize, row.Y, row.Height)));
            }
            x += sw;
        }
        dc.Pop();
    }

    private void DrawItem(DrawingContext dc, int i)
    {
        var it = _items[i];
        if (it.Box.IsEmpty || it.Box.Width <= 0) return;
        var r = it.Box;
        if ((it.Flags & IfSeparator) != 0)
        {
            if (it.Spans.Length > 0) DrawLabel(dc, it, r.X + 4 * _u, r, r.Width - 8 * _u, false, default);
            return;
        }
        bool sel = i == _sel, grid = _head.Layout == LayoutGrid;
        Color selBg = Mcol(Mc.SelBg);
        var bar = new Rect(r.X, r.Y + 1 * _u, r.Width, Math.Max(r.Height - 2 * _u, 1));
        if (sel)
        {
            byte a = _waiting ? (byte)170 : (byte)255;
            double sr = _st.SelRadius * _u;
            switch (_st.Sel)   // select.shape
            {
                case 1:   // outline
                {
                    var op = new Pen(B(WithA(Mcol(Mc.SelBg), a)), 1.5 * _u);
                    op.Freeze();
                    dc.DrawRoundedRectangle(null, op, bar, sr, sr);
                    selBg = Mcol(Mc.MenuBg);
                    break;
                }
                case 2:   // glow: a soft halo and a lighter bar
                    dc.DrawRoundedRectangle(B(WithA(Mcol(Mc.SelBg), (byte)(55 * a / 255))), null,
                                            new Rect(bar.X - 3 * _u, r.Y - 2 * _u, bar.Width + 6 * _u, r.Height + 4 * _u), sr + 3 * _u, sr + 3 * _u);
                    dc.DrawRoundedRectangle(B(WithA(Mcol(Mc.SelBg), (byte)(150 * a / 255))), null, bar, sr, sr);
                    selBg = Mix(Mcol(Mc.MenuBg), Mcol(Mc.SelBg), 150 / 255.0);
                    break;
                case 3:   // underline
                    dc.DrawRectangle(B(WithA(Mcol(Mc.SelBg), a)), null, new Rect(r.X + 8 * _u, r.Bottom - 3 * _u, Math.Max(r.Width - 16 * _u, 0), 2 * _u));
                    selBg = Mcol(Mc.MenuBg);
                    break;
                default:
                    if ((_head.Flags & MfGradient) != 0)
                    {
                        var g = new LinearGradientBrush(WithA(Mcol(Mc.SelBg), a), WithA(Mcol(Mc.SelBg2), a), 0);
                        g.Freeze();
                        dc.DrawRectangle(g, null, bar);
                        selBg = Mix(Mcol(Mc.SelBg), Mcol(Mc.SelBg2), 0.5);
                    }
                    else
                    {
                        dc.DrawRoundedRectangle(B(WithA(Mcol(Mc.SelBg), a)), null, bar, sr, sr);
                    }
                    break;
            }
            if (_st.Marker && _st.Sel != 3)
                dc.DrawRectangle(B(Mcol(Mc.SelMarker)), null, new Rect(bar.X, bar.Y, 3 * _u, bar.Height));   // the bar's height
        }
        else if (grid)
        {
            var pen = new Pen(B(WithA(Mcol(Mc.MenuBorder), 200)), 1 * _u);
            pen.Freeze();
            dc.DrawRoundedRectangle(null, pen, r, 5 * _u, 5 * _u);
        }
        string key = it.Key > 0 && it.Key <= 0x10FFFF ? char.ConvertFromUtf32(it.Key) : "";
        Color kfg = sel ? (it.KeyFg != None ? Colors.White : Mcol(Mc.SelKey)) : it.KeyFg != None ? C(it.KeyFg) : Mcol(Mc.MenuKey);
        bool brackets = (_head.Flags & MfBrackets) != 0;
        if (grid)
        {
            if (_st.Key == 3)   // a chip: the key in a pill of its color
            {
                var kt = Text(key, UiBold, 13, Luma(kfg) > 140 ? Color.FromRgb(0x10, 0x10, 0x10) : Colors.White);
                double cw = kt.Width + 14 * _u, ch = kt.Height + 4 * _u;
                dc.DrawRoundedRectangle(B(kfg), null, new Rect(r.X + (r.Width - cw) / 2, r.Y + 4 * _u, cw, ch), ch / 2, ch / 2);
                dc.DrawText(kt, new Point(r.X + (r.Width - kt.Width) / 2, r.Y + 6 * _u));
            }
            else if (_st.Key != 4)
            {
                var kt = Text(brackets ? $"[{key}]" : key, UiBold, 13, kfg);
                dc.DrawText(kt, new Point(r.X + (r.Width - kt.Width) / 2, r.Y + 6 * _u));
            }
            double lw = LabelW(it), room = r.Width - 12 * _u;
            DrawLabel(dc, it, r.X + (r.Width - Math.Min(lw, room)) / 2, new Rect(r.X, r.Y + r.Height / 2 - 12 * _u, r.Width, 26 * _u),
                      room, sel, selBg);
            if (it.Tag.Length > 0)
            {
                var tt = Text(it.Tag, Ui, 11, sel ? Mcol(Mc.SelFg) : Mcol(Mc.MenuTag));
                dc.DrawText(tt, new Point(r.X + (r.Width - tt.Width) / 2, r.Bottom - 18 * _u));
            }
        }
        else
        {
            double kx = r.X + 10 * _u;
            var parts = brackets ? new[] { ("[", sel ? Mcol(Mc.SelFg) : Mcol(Mc.MenuBracket)), (key, kfg), ("]", sel ? Mcol(Mc.SelFg) : Mcol(Mc.MenuBracket)) }
                                 : new[] { (key, kfg) };
            double kw = parts.Sum(p => TextW(p.Item1, LabelFace, LabelSize));
            if (!sel && it.KeyBg != None && _st.Key < 3)
                dc.DrawRectangle(B(C(it.KeyBg)), null, new Rect(kx - 2 * _u, r.Y + 3 * _u, kw + 4 * _u, r.Height - 6 * _u));
            if (_st.Key == 3)   // a chip: the key in a pill of its color, its text dark or white by contrast
            {
                var ft = Text(key, LabelFace, LabelSize, Luma(kfg) > 140 ? Color.FromRgb(0x10, 0x10, 0x10) : Colors.White);
                double cw = ft.Width + 12 * _u, ch = Math.Max(r.Height - 8 * _u, 1);
                dc.DrawRoundedRectangle(B(kfg), null, new Rect(kx - 4 * _u, r.Y + 4 * _u, cw, ch), ch / 2, ch / 2);
                dc.DrawText(ft, new Point(kx + 2 * _u, MidY(ft, LabelFace, LabelSize, r.Y, r.Height)));
            }
            else if (_st.Key != 4)   // none: no key shown (it still works)
            {
                foreach (var (s, c) in parts)
                {
                    var ft = Text(s, LabelFace, LabelSize, c);
                    dc.DrawText(ft, new Point(kx, MidY(ft, LabelFace, LabelSize, r.Y, r.Height)));
                    kx += ft.WidthIncludingTrailingWhitespace;
                }
            }
            double lx = r.X + (KeyWs + 12 + (brackets && _st.Key < 3 ? 10 : 0)) * _u, tw = TagW(it);
            DrawLabel(dc, it, lx, r, r.Width - (lx - r.X) - tw - 6 * _u, sel, selBg);
            if (tw > 0)
            {
                var tt = Text(it.Tag, Ui, 13, sel ? Mcol(Mc.SelFg) : Mcol(Mc.MenuTag));
                dc.DrawText(tt, new Point(r.Right - 8 * _u - tt.Width, MidY(tt, Ui, 13, r.Y, r.Height)));
            }
        }
    }

    private static Color WithA(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    // ---- a picture screen and its chart (menumod.c draw_picture, draw_chart, chart_*; in the module's units) ----

    private Color Xcol(Xc i) => C(_xc[(int)i]);

    /// <summary>The axis's top: v rounded up to 1, 2, 2.5, 5 or 10 times a power of ten.</summary>
    private static double NiceF(double v)
    {
        if (v <= 0) return 1;
        double e = Math.Pow(10, Math.Floor(Math.Log10(v))), m = v / e;
        return (m <= 1 ? 1 : m <= 2 ? 2 : m <= 2.5 ? 2.5 : m <= 5 ? 5 : 10) * e;
    }

    /// <summary>A number as the axis and tooltips show it: whole numbers plain, big ones in thousands.</summary>
    private static string NumStr(double v)
    {
        double a = Math.Abs(v);
        if (a >= 100000) return (v / 1000).ToString("0", CultureInfo.InvariantCulture) + "k";
        if (a >= 10000) return (v / 1000).ToString("0.0", CultureInfo.InvariantCulture) + "k";
        return v == Math.Floor(v) ? v.ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private Pen ChartPen(Color c, double width)
    {
        var p = new Pen(B(c), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    private (FormattedText Ft, double W) Small(string s, Color c) { var ft = Text(s, Ui, 11, c); return (ft, ft.WidthIncludingTrailingWhitespace); }

    /// <summary>Lines of text in a small box by the pointer, kept inside the window; a color swatch where given.</summary>
    private void Tooltip(DrawingContext dc, double w, double h, (string Text, Color? Swatch)[] lines)
    {
        double u = _u, lh = FontH(Ui, 11) + 3 * u, tw = 0;
        foreach (var (t, sw) in lines) tw = Math.Max(tw, TextW(t, Ui, 11) + (sw != null ? 14 * u : 0));
        double bw = tw + 16 * u, bh = lines.Length * lh + 10 * u, bx = _mouse.X + 14 * u, by = _mouse.Y + 10 * u;
        if (bx + bw > w - 4 * u) bx = _mouse.X - bw - 10 * u;
        if (by + bh > h - 4 * u) by = _mouse.Y - bh - 6 * u;
        double r = 6 * u;
        dc.DrawRoundedRectangle(B(Color.FromArgb(90, 0, 0, 0)), null, new Rect(bx + 2 * u, by + 3 * u, bw, bh), r, r);
        var pen = new Pen(B(Xcol(Xc.Border)), 1 * u);
        pen.Freeze();
        dc.DrawRoundedRectangle(B(WithA(Mix(Xcol(Xc.PanelBg), Colors.Black, 60 / 255.0), 245)), pen, new Rect(bx, by, bw, bh), r, r);
        for (int i = 0; i < lines.Length; i++)
        {
            double tx = bx + 8 * u, ty = by + 5 * u + i * lh;
            if (lines[i].Swatch is Color sc)
            {
                dc.DrawRoundedRectangle(B(sc), null, new Rect(tx, ty + lh / 2 - 5 * u, 8 * u, 8 * u), 2 * u, 2 * u);
                tx += 14 * u;
            }
            dc.DrawText(Text(lines[i].Text, Ui, 11, i == 0 ? Xcol(Xc.Accent) : Xcol(Xc.Text)), new Point(tx, ty));
        }
    }

    /// <summary>Bars, stacked bars and the line: a y axis with gridlines and its numbers, the x labels as many as fit,
    /// a legend for more than one series; hovering a slot lights it and shows a tooltip.</summary>
    private void ChartVertical(DrawingContext dc, Chart c, double x, double y, double w, double h, double ww, double wh)
    {
        int n = c.Labels.Length;
        if (n <= 0) return;
        double u = _u;
        bool stacked = c.Kind == CkStacked, line = c.Kind == CkLine;
        double top = c.Max;
        if (top <= 0)
            for (int i = 0; i < n; i++)
            {
                double v = stacked ? c.Total(i) : 0;
                if (!stacked) for (int s = 0; s < c.Series.Count; s++) v = Math.Max(v, c.V(s, i));
                top = Math.Max(top, v);
            }
        top = NiceF(top);
        double aw = TextW(NumStr(top), Ui, 11) + 10 * u, lh = FontH(Ui, 11) + 6 * u;
        double leg = c.Series.Count > 1 ? FontH(Ui, 13) + 10 * u : 0;
        double px = x + aw, pw = w - aw, py = y + 6 * u, ph = h - lh - 6 * u - leg;
        if (pw < 20 * u || ph < 20 * u) return;
        for (int k = 0; k <= 4; k++)   // gridlines and their numbers
        {
            double gy = py + ph - ph * k / 4;
            dc.DrawRectangle(B(WithA(Xcol(Xc.Grid), (byte)(k == 0 ? 160 : 50))), null, new Rect(px, gy, pw, Math.Max(1 * u, 1)));
            var (ft, fw) = Small(NumStr(top * k / 4), Xcol(Xc.Accent));
            dc.DrawText(ft, new Point(px - 6 * u - fw, gy - ft.Height / 2));
        }
        double slot = pw / n, bw = Math.Max(slot * 0.72, 1);
        int hov = new Rect(px, py, pw, ph + lh).Contains(_mouse) ? Math.Clamp((int)((_mouse.X - px) / slot), 0, n - 1) : -1;
        if (hov >= 0) dc.DrawRectangle(B(WithA(Xcol(Xc.Text), 18)), null, new Rect(px + hov * slot, py, slot, ph));
        if (line)   // each series a line with the area under it filled, and its points
        {
            for (int s = 0; s < c.Series.Count; s++)
            {
                Color col = c.Series[s].Color;
                var pts = Enumerable.Range(0, n).Select(i => new Point(px + slot * (i + 0.5), py + ph - ph * Math.Clamp(c.V(s, i) / top, 0, 1))).ToArray();
                var area = new StreamGeometry();
                using (var g = area.Open())
                {
                    g.BeginFigure(new Point(pts[0].X, py + ph), true, true);
                    foreach (var pt in pts) g.LineTo(pt, false, false);
                    g.LineTo(new Point(pts[^1].X, py + ph), false, false);
                }
                area.Freeze();
                dc.DrawGeometry(B(WithA(col, 40)), null, area);
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(pts[0], false, false);
                    for (int i = 1; i < pts.Length; i++) g.LineTo(pts[i], true, true);
                }
                path.Freeze();
                dc.DrawGeometry(null, ChartPen(col, 2.2 * u), path);
                for (int i = 0; i < n; i++)
                    if (slot >= 10 * u || i == hov)
                    {
                        double r = (i == hov ? 4.5 : 2.5) * u;
                        dc.DrawEllipse(B(col), null, pts[i], r, r);
                    }
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                double bx = px + slot * i + (slot - bw) / 2, bas = py + ph;
                byte a = i == hov ? (byte)255 : (byte)220;
                for (int s = 0; s < c.Series.Count; s++)
                {
                    double v = c.V(s, i), bh = ph * Math.Clamp(v / top, 0, 1);
                    var col = WithA(c.Series[s].Color, a);
                    if (!stacked && c.Series.Count > 1)   // side by side
                    {
                        double sw = bw / c.Series.Count, rr = sw > 6 * u ? 2 * u : 0;
                        dc.DrawRoundedRectangle(B(col), null, new Rect(bx + s * sw, bas - bh, Math.Max(sw - 1 * u, 0.5), bh), rr, rr);
                        continue;
                    }
                    if (bh <= 0) continue;
                    bool topmost = true;
                    for (int s2 = s + 1; s2 < c.Series.Count && stacked; s2++) if (c.V(s2, i) > 0) topmost = false;
                    var rect = new Rect(bx, bas - bh, bw, bh);
                    if (topmost && bw > 6 * u)   // the top one rounded on top only
                    {
                        double rr = Math.Min(3 * u, bh / 2);
                        dc.DrawRoundedRectangle(B(col), null, rect, rr, rr);
                        if (bh > rr) dc.DrawRectangle(B(col), null, new Rect(bx, bas - bh + rr, bw, bh - rr));
                    }
                    else dc.DrawRectangle(B(col), null, rect);
                    if (stacked) bas -= bh;
                }
            }
        }
        double lw = c.Labels.Max(l => TextW(l, Ui, 11));   // the x labels: every few, as many as fit without touching
        int every = Math.Max(c.Every, 1);
        while (every < n && slot * every < lw + 8 * u) every++;
        for (int i = 0; i < n; i += every)
        {
            var (ft, fw) = Small(c.Labels[i], Xcol(Xc.Dim));
            dc.DrawText(ft, new Point(px + slot * (i + 0.5) - fw / 2, py + ph + 4 * u));
        }
        if (leg > 0)   // each series' color and name, centered
        {
            double tw = c.Series.Sum(sr => TextW(sr.Name, Ui, 13) + 34 * u), lx = px + (pw - tw) / 2, ly = py + ph + lh + 6 * u;
            foreach (var (col, name, _) in c.Series)
            {
                dc.DrawRoundedRectangle(B(col), null, new Rect(lx, ly + FontH(Ui, 13) / 2 - 5 * u, 10 * u, 10 * u), 2 * u, 2 * u);
                var ft = Text(name, Ui, 13, Xcol(Xc.Text));
                dc.DrawText(ft, new Point(lx + 16 * u, ly));
                lx += 16 * u + ft.WidthIncludingTrailingWhitespace + 18 * u;
            }
        }
        if (hov >= 0)
        {
            var lines = new List<(string, Color?)> { (c.Labels[hov], null) };
            for (int s = 0; s < c.Series.Count && s < 8; s++)
            {
                var (col, name, _) = c.Series[s];
                lines.Add(($"{name}{(name.Length > 0 ? ": " : "")}{NumStr(c.V(s, hov))} {c.Unit}", col));
            }
            if (stacked && c.Series.Count > 1) lines.Add(($"{NumStr(c.Total(hov))} {c.Unit}", null));
            Tooltip(dc, ww, wh, [.. lines]);
        }
    }

    /// <summary>Horizontal bars: a label each, a track and the bar, its number and its share of the total.</summary>
    private void ChartHbars(DrawingContext dc, Chart c, double x, double y, double w, double h)
    {
        int n = c.Labels.Length;
        if (n <= 0) return;
        double u = _u, top = c.Max, total = 0, lw = 0;
        for (int i = 0; i < n; i++)
        {
            double v = c.V(0, i);
            total += v;
            if (c.Max <= 0) top = Math.Max(top, v);
            lw = Math.Max(lw, TextW(c.Labels[i], Ui, 13));
        }
        if (top <= 0) top = 1;
        lw = Math.Clamp(lw + 12 * u, 60 * u, Math.Max(w * 0.35, 60 * u));
        double rh = Math.Clamp(h / n, 16 * u, 30 * u), nw = TextW("000000 100%", Ui, 13) + 12 * u;
        double bx = x + lw, bwMax = Math.Max(w - lw - nw, 1);
        Color col = c.Series.Count > 0 ? c.Series[0].Color : Xcol(Xc.Accent);
        for (int i = 0; i < n; i++)
        {
            double ry = y + i * rh;
            if (ry + rh > y + h + 1) break;
            bool on = new Rect(x, ry, w, rh).Contains(_mouse);
            if (on) dc.DrawRectangle(B(WithA(Xcol(Xc.Text), 16)), null, new Rect(x - 4 * u, ry, w + 8 * u, rh));
            var lt = Fit(c.Labels[i], Ui, 13, Xcol(Xc.Text), lw - 12 * u);
            dc.DrawText(lt, new Point(x, ry + (rh - lt.Height) / 2));
            double v = c.V(0, i), bwid = bwMax * Math.Clamp(v / top, 0, 1), th = rh * 0.6, tr = rh * 0.3;
            dc.DrawRoundedRectangle(B(WithA(Xcol(Xc.Grid), 40)), null, new Rect(bx, ry + rh * 0.2, bwMax, th), tr, tr);
            if (bwid > 0) dc.DrawRoundedRectangle(B(WithA(col, on ? (byte)255 : (byte)225)), null, new Rect(bx, ry + rh * 0.2, Math.Max(bwid, th), th), tr, tr);
            var nt = Text($"{NumStr(v)}  {(total > 0 ? 100 * v / total : 0):0}%", Ui, 13, on ? Xcol(Xc.Accent) : Xcol(Xc.Dim));
            dc.DrawText(nt, new Point(bx + bwid + 8 * u < bx + bwMax ? bx + bwid + 8 * u : bx + bwMax + 8 * u, ry + (rh - nt.Height) / 2));
        }
    }

    /// <summary>A heat map: rows by columns, each cell from a dim panel shade to the accent by its value.</summary>
    private void ChartHeat(DrawingContext dc, Chart c, double x, double y, double w, double h, double ww, double wh)
    {
        int nr = c.RowL.Length, nc = c.ColL.Length;
        if (nr <= 0 || nc <= 0) return;
        double u = _u, top = c.Max;
        if (c.Max <= 0) foreach (var v in c.Heat) top = Math.Max(top, v);
        if (top <= 0) top = 1;
        double lw = c.RowL.Max(l => TextW(l, Ui, 11)) + 10 * u, lh = FontH(Ui, 11) + 6 * u;
        double cw = (w - lw) / nc, rh = Math.Clamp((h - lh) / nr, 10 * u, 34 * u);
        Color hot = Xcol(Xc.Accent), cold = Mix(Xcol(Xc.PanelBg), Xcol(Xc.Grid), 50 / 255.0);
        double labw = c.ColL.Max(l => TextW(l, Ui, 11));
        int every = 1;
        while (every < nc && cw * every < labw + 6 * u) every++;
        for (int k = 0; k < nc; k += every)
        {
            var (ft, fw) = Small(c.ColL[k], Xcol(Xc.Dim));
            dc.DrawText(ft, new Point(x + lw + cw * (k + 0.5) - fw / 2, y));
        }
        int hr = -1, hc = -1;
        for (int r = 0; r < nr; r++)
        {
            double ry = y + lh + r * rh;
            var (rt, _) = Small(c.RowL[r], Xcol(Xc.Dim));
            dc.DrawText(rt, new Point(x, ry + (rh - rt.Height) / 2));
            for (int k = 0; k < nc; k++)
            {
                double v = c.Heat[r * nc + k], f = Math.Clamp(v / top, 0, 1), cx = x + lw + k * cw;
                var cell = new Rect(cx + 1 * u, ry + 1 * u, Math.Max(cw - 2 * u, 0.5), Math.Max(rh - 2 * u, 0.5));
                double cr = cw > 10 * u && rh > 10 * u ? 3 * u : 0;
                dc.DrawRoundedRectangle(B(Mix(cold, hot, f > 0 ? 0.15 + 0.85 * f : 0)), null, cell, cr, cr);
                if (new Rect(cx, ry, cw, rh).Contains(_mouse))
                {
                    hr = r; hc = k;
                    var pen = new Pen(B(Xcol(Xc.Text)), 1.5 * u);
                    pen.Freeze();
                    dc.DrawRoundedRectangle(null, pen, cell, 3 * u, 3 * u);
                }
            }
        }
        if (hr >= 0)
            Tooltip(dc, ww, wh, [($"{c.RowL[hr]} {c.ColL[hc]}", null), ($"{NumStr(c.Heat[hr * nc + hc])} {c.Unit}", null)]);
    }

    private static readonly uint[] ShareColors = [0x55FFFF, 0xFF55FF, 0xFFFF55, 0x55FF55, 0x5555FF, 0xFF5555, 0xFFFFFF, 0xAAAAAA];

    /// <summary>Parts of a whole as one bar, a legend under it with values and percents.</summary>
    private void ChartShare(DrawingContext dc, Chart c, double x, double y, double w)
    {
        bool bySeries = c.Series.Count > 1;
        int n = bySeries ? c.Series.Count : c.Labels.Length;
        double total = 0;
        for (int i = 0; i < n; i++) total += bySeries ? c.V(i, 0) : c.V(0, i);
        if (total <= 0) return;
        double u = _u, bh = 30 * u, cx = x;
        dc.PushClip(new RectangleGeometry(new Rect(x, y, w, bh), 4 * u, 4 * u));
        for (int i = 0; i < n; i++)
        {
            double v = bySeries ? c.V(i, 0) : c.V(0, i), pw = w * v / total;
            Color col = bySeries ? c.Series[i].Color : C(i < 8 ? ShareColors[i] : 0xAAAAAA);
            if (pw > 0.5) dc.DrawRectangle(B(WithA(col, 230)), null, new Rect(cx, y, pw, bh));
            cx += pw;
        }
        dc.Pop();
        var pen = new Pen(B(WithA(Xcol(Xc.Border), 200)), 1 * u);
        pen.Freeze();
        dc.DrawRoundedRectangle(null, pen, new Rect(x, y, w, bh), 4 * u, 4 * u);
        for (int i = 0; i < n; i++)
        {
            double v = bySeries ? c.V(i, 0) : c.V(0, i);
            Color col = bySeries ? c.Series[i].Color : C(i < 8 ? ShareColors[i] : 0xAAAAAA);
            double ly = y + bh + 12 * u + (i / 3) * (FontH(Ui, 13) + 8 * u), lx = x + (i % 3) * (w / 3);
            dc.DrawRoundedRectangle(B(col), null, new Rect(lx, ly + 3 * u, 10 * u, 10 * u), 2 * u, 2 * u);
            string name = bySeries ? c.Series[i].Name : c.Labels[i];
            dc.DrawText(Text($"{name}  {NumStr(v)}  {100 * v / total:0}%", Ui, 13, Xcol(Xc.Text)), new Point(lx + 16 * u, ly));
        }
    }

    private void DrawChart(DrawingContext dc, Chart c, double x, double y, double w, double h, double ww, double wh)
    {
        double u = _u;
        switch (c.Kind)
        {
            case CkHbars: ChartHbars(dc, c, x, y, w, h); break;
            case CkHeat: ChartHeat(dc, c, x, y, w, h, ww, wh); break;
            case CkShare: ChartShare(dc, c, x, y, w); break;
            case CkGauge:   // a bar of value out of max, its caption beside it
            {
                double gw = w * 0.6, gh = 22 * u, f = c.Max > 0 ? Math.Clamp(c.Value / c.Max, 0, 1) : 0;
                Color col = c.Series.Count > 0 ? c.Series[0].Color : Xcol(Xc.Accent);
                dc.DrawRoundedRectangle(B(WithA(Xcol(Xc.Grid), 50)), null, new Rect(x, y, gw, gh), gh / 2, gh / 2);
                if (f > 0) dc.DrawRoundedRectangle(B(WithA(col, 240)), null, new Rect(x, y, Math.Max(gw * f, gh), gh), gh / 2, gh / 2);
                if (c.Unit.Length > 0)
                {
                    var ft = Text(c.Unit, Ui, 13, Xcol(Xc.Text));
                    dc.DrawText(ft, new Point(x + gw + 14 * u, y + (gh - ft.Height) / 2));
                }
                break;
            }
            case CkSpark:
            {
                int n = c.Labels.Length;
                if (n < 2 || c.Series.Count == 0) break;
                double top = 0, sh = Math.Clamp(h, 20 * u, 60 * u), step = w / (n - 1);
                for (int i = 0; i < n; i++) top = Math.Max(top, c.V(0, i));
                top = NiceF(top);
                Color col = c.Series[0].Color;
                var pts = Enumerable.Range(0, n).Select(i => new Point(x + step * i, y + sh - sh * Math.Clamp(c.V(0, i) / top, 0, 1))).ToArray();
                var area = new StreamGeometry();
                using (var g = area.Open())
                {
                    g.BeginFigure(new Point(pts[0].X, y + sh), true, true);
                    foreach (var pt in pts) g.LineTo(pt, false, false);
                    g.LineTo(new Point(pts[^1].X, y + sh), false, false);
                }
                area.Freeze();
                dc.DrawGeometry(B(WithA(col, 35)), null, area);
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(pts[0], false, false);
                    for (int i = 1; i < n; i++) g.LineTo(pts[i], true, true);
                }
                path.Freeze();
                dc.DrawGeometry(null, ChartPen(col, 2 * u), path);
                break;
            }
            default: ChartVertical(dc, c, x, y, w, h, ww, wh); break;
        }
    }

    /// <summary>A picture screen: the screen panel, the tabs as pills along the top (the current one lit, a click opens
    /// one), the lines above the chart and the notes under it in the mono font, the chart between.</summary>
    private void DrawPicture(DrawingContext dc, double w, double h, double hdrBottom)
    {
        var inner = ScreenPanel(dc, w, h, hdrBottom, Xcol(Xc.PanelBg), Xcol(Xc.Border), Xcol(Xc.Title), Xcol(Xc.Dim), "", "");
        double u = _u, ix = inner.X, iy = inner.Y, iw = inner.Width, ih = inner.Height, plh = FontH(Mono, MonoSize) + 4 * u;
        Color bg = Xcol(Xc.PanelBg);
        _tabHits.Clear();
        if (_tabs.Length > 0)
        {
            double tx = ix, th = 26 * u;
            for (int i = 0; i < _tabs.Length; i++)
            {
                double tw = TextW(_tabs[i], UiBold, 13) + 26 * u;
                if (tx + tw > ix + iw) break;
                var pill = new Rect(tx, iy, tw, th);
                bool on = i == _tab, hv = pill.Contains(_mouse);
                if (on) dc.DrawRoundedRectangle(B(Xcol(Xc.TabBg)), null, pill, th / 2, th / 2);
                else if (hv) dc.DrawRoundedRectangle(B(WithA(Xcol(Xc.TabBg), 70)), null, pill, th / 2, th / 2);
                else
                {
                    var pen = new Pen(B(WithA(Xcol(Xc.Border), 160)), 1 * u);
                    pen.Freeze();
                    dc.DrawRoundedRectangle(null, pen, pill, th / 2, th / 2);
                }
                var ft = Text(_tabs[i], UiBold, 13, on ? Xcol(Xc.TabFg) : Xcol(Xc.Text));
                dc.DrawText(ft, new Point(tx + (tw - ft.Width) / 2, iy + (th - ft.Height) / 2));
                _tabHits.Add((pill, i));
                tx += tw + 8 * u;
            }
            iy += th + 14 * u;
            ih -= th + 14 * u;
        }
        foreach (var line in _heads)   // the lines above the chart (their columns line up)
        {
            DrawSLine(dc, line, Mono, MonoSize, ix, iy, iw, plh, Xcol(Xc.Text), bg);
            iy += plh;
            ih -= plh;
        }
        if (_heads.Length > 0) { iy += 10 * u; ih -= 10 * u; }
        double notesH = _notes.Length > 0 ? _notes.Length * plh + 10 * u : 0;
        for (int i = 0; i < _notes.Length; i++)
            DrawSLine(dc, _notes[i], Mono, MonoSize, ix, iy + ih - notesH + 10 * u + i * plh, iw, plh, Xcol(Xc.Dim), bg);
        if (_hasChart && _chart != null && ih - notesH - 6 * u > 0) DrawChart(dc, _chart, ix, iy, iw, ih - notesH - 6 * u, w, h);
        else if (_picImage != null && ih - notesH - 6 * u > 0) DrawPicImage(dc, ix, iy, iw, ih - notesH - 6 * u);
    }

    /// <summary>A picture screen's image, as large as fits, centered: art crisp (nearest pixel, any scale: whole
    /// multiples only left a 640-pixel piece small in a big window), a photo smoothly.</summary>
    private void DrawPicImage(DrawingContext dc, double x, double y, double w, double h)
    {
        var img = _picImage;
        if (img == null || img.PixelWidth <= 0 || img.PixelHeight <= 0) return;
        double pw = img.PixelWidth, ph = img.PixelHeight, s = Math.Min(w / pw, h / ph);
        var r = new Rect(x + (w - pw * s) / 2, y + (h - ph * s) / 2, pw * s, ph * s);
        var g = new DrawingGroup();
        RenderOptions.SetBitmapScalingMode(g, _picSmooth ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
        g.Children.Add(new ImageDrawing(img, r));
        g.Freeze();
        dc.DrawDrawing(g);
    }

    // ---- a form (menumod.c draw_form, in the module's units) ----

    private const double FormRow = 36;
    private Color Fcol(Fc i) => C(_fc[(int)i]);

    /// <summary>A box like the menu's, 62% of the window wide, centered in the room under the header: labels in a
    /// column, each value in a rounded field (the active one lit, with the marker and a blinking caret), a choice's
    /// choices as pills; the error and the active field's help (else the hint) under the fields.</summary>
    private void DrawForm(DrawingContext dc, double w, double h, double hdrBottom)
    {
        _fieldHits.Clear();
        if (_fields.Count == 0) return;
        double u = _u, top = hdrBottom;
        double labelW = _fields.Max(f => TextW(f.Label, UiBold, 13));
        double bw = Math.Clamp(w * 0.62, 440 * u, Math.Max(w - 40 * u, 440 * u)), pad = (_st.Padding + 6) * u;
        labelW = Math.Min(labelW, bw * 0.4);
        double lineUi = FontH(Ui, 13), titleH = FontH(UiBold, 17);
        double foot = (_ferr.Length > 0 ? lineUi + 6 * u : 0) + lineUi + 12 * u;
        double bh = _fields.Count * FormRow * u + 2 * pad + foot + (_st.Title == 1 ? titleH + 10 * u : 0);
        double bottom = h - StatusHs * u - 8 * u;
        double x = (w - bw) / 2 + w * _st.X / 100, y = top + 26 * u + (bottom - top - 26 * u - bh) / 2;
        if (_st.Valign == 1) y = top + 26 * u;
        else if (_st.Valign == 3) y = bottom - bh;
        y += h * _st.Y / 100;
        if (y + bh > bottom) y = bottom - bh;
        if (y < top + 26 * u && bottom - bh >= top + 26 * u) y = top + 26 * u;
        if (y < 4 * u) y = 4 * u;
        var box = new Rect(x, y, bw, bh);
        Color bg = Fcol(Fc.FormBg);
        Panel(dc, box, bg, Fcol(Fc.Border));
        double fy = y + pad;
        if (_head.Title.Length > 0 && _st.Title == 0)
        {
            var t = Text(_head.Title, UiBold, 17, Fcol(Fc.Title));
            double tx = x + 18 * u, cutH = Math.Max(4, 4 + (_st.Border - 1.5)) * u;
            if (_st.Border > 0) dc.DrawRectangle(B(WithA(bg, Alpha)), null, new Rect(tx - 8 * u, y - cutH / 2, t.Width + 16 * u, cutH));
            dc.DrawText(t, new Point(tx, y - t.Height / 2));
        }
        else if (_head.Title.Length > 0 && _st.Title == 1)
        {
            dc.DrawText(Text(_head.Title, UiBold, 17, Fcol(Fc.Title)), new Point(x + pad, fy - 4 * u));
            fy += titleH + 10 * u;
        }
        double lx = x + pad, vx = lx + labelW + 18 * u, vw = x + bw - pad - vx;
        bool caretOn = (DateTime.UtcNow - _caretAt).TotalMilliseconds < 600 || (long)(Now / 530) % 2 == 0;
        for (int i = 0; i < _fields.Count; i++)
        {
            var f = _fields[i];
            bool on = i == _fact;
            double ry = fy + i * FormRow * u, rh = (FormRow - 8) * u;
            var lab = Fit(f.Label, UiBold, 13, on ? Fcol(Fc.LabelOn) : Fcol(Fc.Label), labelW);
            dc.DrawText(lab, new Point(lx, ry + (rh - lab.Height) / 2));
            if (f.Choice)   // the choices as pills, the value's filled in the marker color
            {
                double cx = vx;
                int sel = ChoiceIndex(f);
                for (int c = 0; c < f.Choices.Length; c++)
                {
                    double cw = TextW(f.Choices[c], Ui, 13) + 22 * u;
                    if (cx + cw > vx + vw) break;
                    var pill = new Rect(cx, ry + 2 * u, cw, rh - 4 * u);
                    double pr = pill.Height / 2;
                    if (c == sel)
                    {
                        dc.DrawRoundedRectangle(B(Fcol(Fc.Marker)), null, pill, pr, pr);
                    }
                    else
                    {
                        var pp = new Pen(B(WithA(on ? Fcol(Fc.LabelOn) : Fcol(Fc.Label), 140)), 1 * u);
                        pp.Freeze();
                        dc.DrawRoundedRectangle(null, pp, pill, pr, pr);
                    }
                    Color tc = c == sel ? (Luma(Fcol(Fc.Marker)) > 140 ? Color.FromRgb(0x10, 0x10, 0x10) : Colors.White) : Fcol(Fc.Label);
                    var ct = Text(f.Choices[c], Ui, 13, tc);
                    dc.DrawText(ct, new Point(cx + (cw - ct.Width) / 2, pill.Y + (pill.Height - ct.Height) / 2));
                    _fieldHits.Add((new Rect(cx, ry, cw, rh), i, c, 0));
                    cx += cw + 8 * u;
                }
                if (on) dc.DrawRectangle(B(Fcol(Fc.Marker)), null, new Rect(vx - 10 * u, ry + 4 * u, 3 * u, rh - 8 * u));
            }
            else
            {
                var field = new Rect(vx, ry, Math.Max(vw, 1), rh);
                double fr = _st.SelRadius * u;
                dc.DrawRoundedRectangle(B(on ? Fcol(Fc.FieldBgOn) : WithA(Fcol(Fc.FieldBg), 150)), null, field, fr, fr);
                if (on && _st.Marker) dc.DrawRectangle(B(Fcol(Fc.Marker)), null, new Rect(vx, ry, 3 * u, rh));
                string shown = f.Secret ? new string('•', RuneCount(f.Value)) : f.Value;
                int scur = f.Secret ? RuneCount(f.Value[..f.Cur]) : f.Cur;
                double tx = vx + 10 * u, tw = vw - 20 * u, cxw = TextW(shown[..scur], Ui, 13);
                double shift = cxw > tw - 4 * u ? cxw - (tw - 4 * u) : 0;   // keep the caret in view
                var vt = Text(shown, Ui, 13, Fcol(Fc.FieldText));
                dc.PushClip(new RectangleGeometry(new Rect(tx, ry, Math.Max(tw, 0), rh)));
                dc.DrawText(vt, new Point(tx - shift, MidY(vt, Ui, 13, ry, rh)));
                dc.Pop();
                if (on && caretOn && !_waiting)
                    dc.DrawRectangle(B(Fcol(Fc.Marker)), null, new Rect(tx - shift + cxw, ry + 6 * u, 2 * u, rh - 12 * u));
                _fieldHits.Add((field, i, -1, tx - shift));
            }
        }
        double hy = fy + _fields.Count * FormRow * u + 4 * u;
        if (_ferr.Length > 0)
        {
            dc.DrawText(Fit(_ferr, Ui, 13, Fcol(Fc.Error), bw - 2 * pad), new Point(lx, hy));
            hy += lineUi + 6 * u;
        }
        string hint = _fact < _fields.Count && _fields[_fact].Help.Length > 0 ? _fields[_fact].Help : _fhint;
        if (hint.Length > 0) dc.DrawText(Fit(hint, Ui, 13, Fcol(Fc.Hint), bw - 2 * pad), new Point(lx, hy));
        double fade = FadeIn;
        if (fade < 1) dc.DrawRectangle(B(WithA(bg, (byte)(255 * (1 - fade)))), null, box);
    }

    // ---- pages and lists (menumod.c screen_panel, draw_page, draw_list, in the module's units) ----

    private static readonly Typeface Mono = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private const double MonoSize = 13, MarkW = 14;
    private double PageLH => FontH(Mono, MonoSize) + 3 * _u;
    private Color Pcol(Pc i) => C(_pc[(int)i]);
    private Color Lcol(Lc i) => C(_lc[(int)i]);

    /// <summary>Text in face at size, one line, cut with an ellipsis at maxW.</summary>
    private FormattedText Fit(string s, Typeface face, double size, Color c, double maxW)
    {
        var ft = Text(s, face, size, c);
        ft.MaxTextWidth = Math.Max(maxW, 1);
        ft.MaxLineCount = 1;
        ft.Trimming = TextTrimming.CharacterEllipsis;
        return ft;
    }

    /// <summary>One line of spans from x in a row (y, h), cut at w: each span its own color (none: def) and background,
    /// pulsing, shimmering or blinking where it says.</summary>
    private void DrawSLine(DrawingContext dc, Span[] spans, Typeface face, double size, double x, double y, double w, double h,
                           Color def, Color under)
    {
        double x0 = x;
        dc.PushClip(new RectangleGeometry(new Rect(x0, y, Math.Max(w, 0), Math.Max(h, 0))));
        foreach (var s in spans)
        {
            if (x >= x0 + w) break;
            Color fg = s.Fg != None ? C(s.Fg) : def;
            double sw = TextW(s.Text, face, size);
            if (s.Bg != None && !(s.Fx == FxBlink && (long)(Now / 500) % 2 == 1))
                dc.DrawRectangle(B(C(s.Bg)), null, new Rect(x, y + 1 * _u, sw, Math.Max(h - 2 * _u, 0)));
            if (s.Fx == FxPulse)
                fg = Mix(Mix(fg, under, 0.5), fg, 0.5 + 0.5 * Math.Sin(Now / 1000.0 * 3.6));
            if (s.Fx == FxShimmer)
            {
                double pos = (Now / 1400.0 % 1.8) * (sw + 60 * _u) - 30 * _u, cx = x;
                foreach (var rune in s.Text.EnumerateRunes())
                {
                    string ch = rune.ToString();
                    double cw = TextW(ch, face, size);
                    double glint = 1 - Math.Clamp(Math.Abs(cx + cw / 2 - x - pos) / (24 * _u), 0, 1);
                    var ft = Text(ch, face, size, Mix(fg, Colors.White, glint * 0.85));
                    dc.DrawText(ft, new Point(cx, MidY(ft, face, size, y, h)));
                    cx += cw;
                }
            }
            else
            {
                var ft = Text(s.Text, face, size, fg);
                dc.DrawText(ft, new Point(x, MidY(ft, face, size, y, h)));
            }
            x += sw;
        }
        dc.Pop();
    }

    /// <summary>The panel a page or list goes in, under the header down to above the status bar (the news's place):
    /// the title on its top border, "Esc Back" on its bottom border right, a list's edge keys left of it and its footer
    /// on the left. Its inside comes back.</summary>
    private Rect ScreenPanel(DrawingContext dc, double w, double h, double hdrBottom, Color bg, Color border, Color title,
                             Color foot, string edge, string footer)
    {
        double u = _u;
        bool big = _isList && (_lflags & LfBig) != 0;
        double x = (big ? 8 : 14) * u, pw = w - 2 * x, y = hdrBottom + 14 * u;
        double bottom = h - StatusHs * u - 8 * u;
        if (bottom - y < 80 * u) y = Math.Max(bottom - 80 * u, 14 * u);
        double ph = Math.Max(bottom - y, 1);
        var panel = new Rect(x, y, pw, ph);
        Panel(dc, panel, bg, border, 8.0 / 6);
        var cut = B(WithA(bg, Alpha));
        double bh = Math.Max(4, 4 + (_st.Border - 1.5)) * u;
        if (_head.Title.Length > 0 && _st.Title != 2)
        {
            var t = Text(_head.Title, UiBold, 17, title);
            double tx = x + 20 * u;
            if (_st.Border > 0) dc.DrawRectangle(cut, null, new Rect(tx - 8 * u, y - bh / 2, t.Width + 16 * u, bh));
            dc.DrawText(t, new Point(tx, y - t.Height / 2));
        }
        double rx = x + pw - 22 * u;
        foreach (var label in new[] { "Esc Back", edge })
        {
            if (label.Length == 0) continue;
            var t = Text(label, Ui, 13, foot);
            if (_st.Border > 0) dc.DrawRectangle(cut, null, new Rect(rx - t.Width - 6 * u, y + ph - bh / 2, t.Width + 12 * u, bh));
            dc.DrawText(t, new Point(rx - t.Width, y + ph - t.Height / 2));
            rx -= t.Width + 20 * u;
        }
        if (footer.Length > 0)
        {
            var t = Text(footer, Ui, 13, foot);
            if (_st.Border > 0) dc.DrawRectangle(cut, null, new Rect(x + 14 * u, y + ph - bh / 2, t.Width + 12 * u, bh));
            dc.DrawText(t, new Point(x + 20 * u, y + ph - t.Height / 2));
        }
        double fade = FadeIn;
        if (fade < 1) dc.DrawRectangle(B(WithA(bg, (byte)(255 * (1 - fade)))), null, panel);
        return new Rect(x + 22 * u, y + 20 * u, Math.Max(pw - 54 * u, 1), Math.Max(ph - 38 * u, 1));
    }

    private void ScrollEase()
    {
        _scrollTo = Math.Clamp(_scrollTo, 0, _scrollMax);
        _scroll += (_scrollTo - _scroll) * 0.35;
        if (Math.Abs(_scrollTo - _scroll) < 0.5) _scroll = _scrollTo;
    }

    /// <summary>The scroll bar on the panel's right and the fade at the bottom when there's more, as the news.</summary>
    private void ScreenScrollbar(DrawingContext dc, Rect inner, Color bg, Color border)
    {
        if (_scrollMax <= 0) return;
        double u = _u;
        if (_scroll < _scrollMax - 1)
            for (int k = 0; k < 12; k++)
                dc.DrawRectangle(B(WithA(bg, (byte)(k * 20))), null, new Rect(inner.X - 8 * u, inner.Bottom - 24 * u + k * 2 * u, inner.Width + 16 * u, 2 * u));
        double ih = inner.Height, th = Math.Clamp(ih * ih / (ih + _scrollMax), Math.Min(24 * u, ih), ih), ty = inner.Y + (ih - th) * (_scroll / _scrollMax);
        dc.DrawRoundedRectangle(B(WithA(border, 50)), null, new Rect(inner.Right + 12 * u, inner.Y, 4 * u, ih), 2 * u, 2 * u);
        dc.DrawRoundedRectangle(B(WithA(border, 220)), null, new Rect(inner.Right + 12 * u, ty, 4 * u, th), 2 * u, 2 * u);
    }

    /// <summary>A page: its column headings and a rule, then its lines in the mono font (columns lined up with spaces
    /// stay lined up), scrolled.</summary>
    private void DrawPage(DrawingContext dc, double w, double h, double hdrBottom)
    {
        var inner = ScreenPanel(dc, w, h, hdrBottom, Pcol(Pc.PanelBg), Pcol(Pc.Border), Pcol(Pc.Title), Pcol(Pc.Foot), "", "");
        double lh = PageLH, ix = inner.X, iy = inner.Y, iw = inner.Width, ih = inner.Height;
        Color bg = Pcol(Pc.PanelBg);
        if (_pageHdr.Length > 0)
        {
            DrawSLine(dc, _pageHdr, Mono, MonoSize, ix, iy, iw, lh, Pcol(Pc.Header), bg);
            dc.DrawRectangle(B(WithA(Pcol(Pc.Rule), 200)), null, new Rect(ix, iy + lh + 2 * _u, iw, Math.Max(1 * _u, 1)));
            iy += lh + 8 * _u;
            ih = Math.Max(ih - lh - 8 * _u, 1);
        }
        _viewH = ih;
        _scrollMax = Math.Max(_lines.Count * lh - ih, 0);
        ScrollEase();
        dc.PushClip(new RectangleGeometry(new Rect(ix - 4 * _u, iy, iw + 8 * _u, ih)));
        for (int i = (int)(_scroll / lh); i < _lines.Count; i++)
        {
            double y = iy + i * lh - _scroll;
            if (y > iy + ih) break;
            DrawSLine(dc, _lines[i], Mono, MonoSize, ix, y, iw, lh, Pcol(Pc.Text), bg);
        }
        dc.Pop();
        ScreenScrollbar(dc, new Rect(ix, iy, iw, ih), bg, Pcol(Pc.Border));
    }

    private double RowH(LRow r)
    {
        if ((r.Flags & LiHeading) != 0) return FontH(UiBold, 13) + 12 * _u;
        double rh = _st.Height * _u;
        if ((_lflags & LfSubBelow) == 0 && r.Sub.Length > 0) rh += FontH(Ui, 11) + 2 * _u;
        return rh;
    }

    /// <summary>The columns' left edges and widths across iw: a column's width is its text cells, the ones of width 0
    /// share what's left; all shrunk together when they don't fit.</summary>
    private (double[] X, double[] W) ListCols(double ix, double iw)
    {
        double u = _u, cell = TextW("0", Ui, 13) + 0.5 * u, fix = 0;
        int flex = 0, n = _lcols.Length;
        foreach (var (cw0, _) in _lcols) { if (cw0 > 0) fix += cw0 * cell + 12 * u; else flex++; }
        double room = iw - MarkW * u, scale = 1;
        if (fix > room - flex * 60 * u) scale = (room - flex * 60 * u) / Math.Max(fix, 1);
        scale = Math.Max(scale, 0.3);
        double rest = room - fix * scale, x = ix + MarkW * u;
        var cx = new double[n];
        var cw = new double[n];
        for (int c = 0; c < n; c++)
        {
            cw[c] = Math.Max(_lcols[c].W > 0 ? _lcols[c].W * cell * scale + 12 * u * scale : (flex > 0 ? rest / flex : 0), 20 * u);
            cx[c] = x;
            x += cw[c];
        }
        return (cx, cw);
    }

    /// <summary>A list: column titles and a rule, the rows (headings, marks, indents, subs) with the selection in the
    /// style's shape, the selected row's sub and the screen's keys at the bottom.</summary>
    private void DrawList(DrawingContext dc, double w, double h, double hdrBottom)
    {
        var inner = ScreenPanel(dc, w, h, hdrBottom, Lcol(Lc.PanelBg), Lcol(Lc.Border), Lcol(Lc.Title), Lcol(Lc.Foot), _ledge, _lfooter);
        double u = _u, ix = inner.X, iy = inner.Y, iw = inner.Width, ih = inner.Height;
        Color bg = Lcol(Lc.PanelBg);
        var (cx, cw) = ListCols(ix, iw);
        _rowHits.Clear();
        if (_lcols.Any(c => c.Title.Length > 0))   // the column titles and a rule
        {
            double hh = FontH(UiBold, 13) + 6 * u;
            for (int c = 0; c < _lcols.Length; c++)
            {
                if (_lcols[c].Title.Length == 0) continue;
                var ft = Fit(_lcols[c].Title, UiBold, 13, Lcol(Lc.Accent), cw[c] - 8 * u);
                dc.DrawText(ft, new Point(cx[c] + 4 * u, iy + (hh - ft.Height) / 2));
            }
            dc.DrawRectangle(B(WithA(Lcol(Lc.Border), 160)), null, new Rect(ix, iy + hh + 1 * u, iw, Math.Max(1 * u, 1)));
            iy += hh + 6 * u;
            ih -= hh + 6 * u;
        }
        // the bottom: the selected row's sub (sub below) and the screen's keys, under a rule
        string sub = (_lflags & LfSubBelow) != 0 && RowOk(_lsel) ? _rows[_lsel].Sub : "";
        double footH = (sub.Length > 0 ? FontH(Ui, 13) + 6 * u : 0) + (_lkeys.Length > 0 ? FontH(Ui, 11) + 6 * u : 0);
        if (footH > 0)
        {
            ih -= footH + 8 * u;
            double fy = iy + ih + 6 * u;
            dc.DrawRectangle(B(WithA(Lcol(Lc.Border), 160)), null, new Rect(ix, fy, iw, Math.Max(1 * u, 1)));
            fy += 5 * u;
            if (sub.Length > 0)
            {
                dc.DrawText(Fit(sub, Ui, 13, Lcol(Lc.Text), iw), new Point(ix, fy));
                fy += FontH(Ui, 13) + 6 * u;
            }
            if (_lkeys.Length > 0) dc.DrawText(Fit(_lkeys, Ui, 11, Lcol(Lc.Foot), iw), new Point(ix, fy));
        }
        ih = Math.Max(ih, 1);
        _viewH = ih;
        if (_rows.Count == 0)
        {
            if (_lempty.Length > 0)
            {
                var ft = Text(_lempty, Ui, 13, Lcol(Lc.Dim));
                dc.DrawText(ft, new Point(ix + (iw - ft.Width) / 2, iy + ih / 2 - 8 * u));
            }
            return;
        }
        double y = 0;   // each row's place, from the top of the rows
        foreach (var r in _rows) { r.Y = y; r.H = RowH(r); y += r.H; }
        _scrollMax = Math.Max(y - ih, 0);
        if (RowOk(_lsel))   // keep the selection in view
        {
            var r = _rows[_lsel];
            if (r.Y < _scrollTo) _scrollTo = r.Y;
            if (r.Y + r.H > _scrollTo + ih) _scrollTo = r.Y + r.H - ih;
        }
        if (_listSnap)   // shown at its selection at once (Last callers opens at its newest row, at the bottom)
        {
            _scrollTo = Math.Clamp(_scrollTo, 0, _scrollMax);
            _scroll = _scrollTo;
            _listSnap = false;
        }
        ScrollEase();
        double rh = _st.Height * u, sr = _st.SelRadius * u;
        dc.PushClip(new RectangleGeometry(new Rect(ix - 10 * u, iy, iw + 20 * u, ih)));
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            double ry = iy + r.Y - _scroll;
            if (ry + r.H < iy) continue;
            if (ry > iy + ih) break;
            if ((r.Flags & LiHeading) != 0)
            {
                double hx = ix;
                foreach (var col in r.Cols)
                {
                    DrawSLine(dc, col, UiBold, 13, hx, ry + 4 * u, iw - (hx - ix), r.H - 4 * u, Lcol(Lc.Accent2), bg);
                    hx += TextW(" ", UiBold, 13) + col.Sum(s => TextW(s.Text, UiBold, 13));
                }
                continue;
            }
            bool sel = i == _lsel;
            Color under = bg, def = (r.Flags & LiDim) != 0 ? Lcol(Lc.Dim) : (r.Flags & LiBold) != 0 ? Lcol(Lc.Bright) : Lcol(Lc.Text);
            var bar = new Rect(ix - 6 * u, ry + 1 * u, iw + 12 * u, Math.Max(rh - 2 * u, 1));
            if (sel)
            {
                byte a = _waiting ? (byte)170 : (byte)255;
                Color sb = Mcol(Mc.SelBg);
                switch (_st.Sel)
                {
                    case 1:
                    {
                        var op = new Pen(B(WithA(sb, a)), 1.5 * u);
                        op.Freeze();
                        dc.DrawRoundedRectangle(null, op, bar, sr, sr);
                        break;
                    }
                    case 2:
                        dc.DrawRoundedRectangle(B(WithA(sb, (byte)(55 * a / 255))), null,
                                                new Rect(ix - 9 * u, ry - 2 * u, iw + 18 * u, rh + 4 * u), sr + 3 * u, sr + 3 * u);
                        dc.DrawRoundedRectangle(B(WithA(sb, (byte)(150 * a / 255))), null, bar, sr, sr);
                        under = Mix(under, sb, 150 / 255.0);
                        break;
                    case 3:
                        dc.DrawRectangle(B(WithA(sb, a)), null, new Rect(ix, ry + rh - 3 * u, iw, 2 * u));
                        break;
                    default:
                        if ((_head.Flags & MfGradient) != 0)
                        {
                            var g = new LinearGradientBrush(WithA(sb, a), WithA(Mcol(Mc.SelBg2), a), 0);
                            g.Freeze();
                            dc.DrawRectangle(g, null, bar);
                            under = Mix(sb, Mcol(Mc.SelBg2), 0.5);
                        }
                        else
                        {
                            dc.DrawRoundedRectangle(B(WithA(sb, a)), null, bar, sr, sr);
                            under = sb;
                        }
                        break;
                }
                if (_st.Marker && _st.Sel != 3)
                    dc.DrawRectangle(B(Mcol(Mc.SelMarker)), null, new Rect(bar.X, bar.Y, 3 * u, bar.Height));
                if (_st.Sel == 0 || _st.Sel == 2) def = Mcol(Mc.SelFg);
            }
            else if (_st.Hover && new Rect(ix - 6 * u, ry, iw + 12 * u, r.H).Contains(_mouse))
            {
                dc.DrawRoundedRectangle(B(Mix(bg, Mcol(Mc.SelBg), 60 / 255.0)), null, bar, sr, sr);
            }
            var face = (r.Flags & LiBold) != 0 ? UiBold : Ui;
            if (r.Mark.Length > 0)
            {
                var mt = Text(r.Mark, Ui, 13, sel ? def : Lcol(Lc.Mark));
                dc.DrawText(mt, new Point(ix, MidY(mt, Ui, 13, ry, rh)));
            }
            for (int c = 0; c < r.Cols.Length && c < _lcols.Length; c++)
            {
                double ind = c == 0 ? r.Indent * 14 * u : 0;
                double x = cx[c] + 4 * u + ind, cwid = cw[c] - 8 * u - ind;
                if (cwid > 4 * u) DrawSLine(dc, r.Cols[c], face, 13, x, ry, cwid, rh, def, under);
            }
            if ((_lflags & LfSubBelow) == 0 && r.Sub.Length > 0)
                dc.DrawText(Fit(r.Sub, Ui, 11, sel ? def : Lcol(Lc.Dim), iw - 30 * u),
                            new Point(cx.Length > 0 ? cx[0] + 4 * u + r.Indent * 14 * u : ix, ry + rh - 2 * u));
            _rowHits.Add((new Rect(ix - 6 * u, Math.Max(ry, iy), iw + 12 * u, Math.Max(Math.Min(ry + r.H, iy + ih) - Math.Max(ry, iy), 0)), i));
        }
        dc.Pop();
        ScreenScrollbar(dc, new Rect(ix, iy, iw, ih), bg, Lcol(Lc.Border));
    }

    // ---- the news screen (menumod.c draw_news, in the module's units) ----

    private const double StatH = 24;

    /// <summary>A line of text in face at size: its box's height and the module's 6 between lines.</summary>
    private double LineH(Typeface face, double size) => Text("Hg", face, size, Colors.White).Height + 6 * _u;
    private double FontH(Typeface face, double size) => Text("Hg", face, size, Colors.White).Height;

    private NewsRun Run(double x, double y, double w, double h, string text, Typeface face, double size, Color fg,
                        uint bg = None, byte fx = 0)
    {
        var r = new NewsRun { X = x, Y = y, W = w, H = h, Text = text, Face = face, Size = size, Fg = fg, Bg = bg, Fx = fx };
        if (fx != FxPulse && fx != FxShimmer) r.Ft = Text(text, face, size, fg);
        return r;
    }

    /// <summary>Spans laid out from (x, y), wrapped at words to w ('\n' breaks the line); y ends under the last line.
    /// A span keeps its own color (none: def) and background.</summary>
    private void Flow(List<NewsRun> runs, Typeface face, double size, Span[] spans, double x, double w, ref double y, Color def)
    {
        if (spans.Length == 0) return;
        double lh = LineH(face, size), cx = x;
        foreach (var s in spans)
        {
            Color fg = s.Fg != None ? C(s.Fg) : def;
            string t = s.Text;
            int p = 0;
            while (p < t.Length)
            {
                if (t[p] == '\n') { cx = x; y += lh; p++; continue; }
                int q = p;   // a word and the spaces after it
                while (q < t.Length && t[q] != ' ' && t[q] != '\n') q++;
                int word = q;
                while (q < t.Length && t[q] == ' ') q++;
                double ww = TextW(t[p..word], face, size);
                if (cx > x && cx + ww > x + w)
                {
                    cx = x;
                    y += lh;
                    while (p < q && t[p] == ' ') p++;   // no spaces at a line's start
                }
                if (p < q)
                {
                    double wall = TextW(t[p..q], face, size);
                    var run = Run(cx, y, wall, lh, t[p..q], face, size, fg, s.Bg, s.Fx);
                    int ln = _newsLinks ? LinkLen(t[p..word]) : 0;
                    if (ln > 0)
                    {
                        run.Url = t[p..(p + ln)];
                        run.LinkW = TextW(run.Url, face, size);
                    }
                    runs.Add(run);
                    cx += wall;
                }
                p = q;
            }
        }
        y += lh;
    }

    /// <summary>How much of a word is a web address (Rainwire menumod.c link_len): it starts, any case, with https://,
    /// http:// or www., trailing punctuation left out, at least 3 characters after the prefix; 0 when it isn't one.</summary>
    private static int LinkLen(string w)
    {
        int skip = w.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
                 : w.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7
                 : w.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
        if (skip == 0) return 0;
        int n = w.Length;
        while (n > skip && ".,;:!?)]}'\"".Contains(w[n - 1])) n--;
        return n - skip >= 3 ? n : 0;
    }

    /// <summary>A link clicked in the news: opened in the browser here (www. as http://), never sent to the board.</summary>
    private static void OpenLink(string text)
    {
        string url = text.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "http://" + text : text;
        if (!Services.TraceSessionManager.IsWebUrl(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // no browser registered: nothing to do
        }
    }

    private string? LinkAt(Point p)
    {
        foreach (var (box, url) in _linkHits)
            if (box.Contains(p)) return url;
        return null;
    }

    /// <summary>The news laid out w wide from y 0: the newest item, the Earlier rule, the older items with their dates
    /// in a column (over their titles when that column would take more than 30%).</summary>
    private void LayoutNews(double w)
    {
        var runs = new List<NewsRun>();
        double dateW = 0, y = 0, fh = FontH(UiBold, 13);
        for (int i = 1; i < _news.Count; i++)
            if (_news[i].Date.Length > 0) dateW = Math.Max(dateW, TextW(_news[i].Date, UiBold, 13) + 18 * _u);
        if (dateW > w * 0.3) dateW = 0;
        for (int i = 0; i < _news.Count; i++)
        {
            var it = _news[i];
            if (i == 0)
            {
                if (it.Date.Length > 0)
                {
                    runs.Add(Run(0, y, 0, fh, it.Date, UiBold, 13, Ncol(Nc.LatestDate)));
                    y += fh + 4 * _u;
                }
                Flow(runs, UiBold, 17, it.Title, 0, w, ref y, Ncol(Nc.LatestHead));
                y += 2 * _u;
                Flow(runs, Ui, 13, it.Text, 0, w, ref y, Ncol(Nc.LatestText));
                continue;
            }
            if (i == 1)
            {
                y += 14 * _u;
                double tw = _earlier.Length > 0 ? TextW(_earlier, UiBold, 13) + 16 * _u : 0;
                if (tw > 0) runs.Add(Run(0, y, tw, fh, _earlier, UiBold, 13, Ncol(Nc.Title)));
                runs.Add(new NewsRun { X = tw, Y = y, W = w - tw, H = fh, Rule = true, Fg = Ncol(Nc.Rule) });
                y += fh + 12 * _u;
            }
            else
            {
                y += 12 * _u;
            }
            if (it.Date.Length > 0)
            {
                runs.Add(Run(0, y + 3 * _u, 0, fh, it.Date, UiBold, 13, Ncol(Nc.Date)));
                if (dateW == 0) y += fh + 2 * _u;
            }
            Flow(runs, UiBold, 13, it.Title, dateW, w - dateW, ref y, Ncol(Nc.Head));
            Flow(runs, Ui, 13, it.Text, dateW, w - dateW, ref y, Ncol(Nc.Text));
        }
        _newsRuns = runs;
        _newsH = y;
        _newsLaidW = w;
        _newsLaidU = _u;
    }

    private Color Ncol(Nc i) => C(_nc[(int)i]);

    private void DrawNewsRun(DrawingContext dc, NewsRun r, double x, double y)
    {
        if (r.Rule)
        {
            dc.DrawRectangle(B(WithA(r.Fg, 200)), null, new Rect(x + r.X, y + r.Y + r.H / 2, Math.Max(r.W, 0), Math.Max(1 * _u, 1)));
            return;
        }
        if (r.Bg != None && !(r.Fx == FxBlink && (long)(Now / 500) % 2 == 1))
            dc.DrawRectangle(B(C(r.Bg)), null, new Rect(x + r.X, y + r.Y + 1 * _u, r.W, r.H - 2 * _u));
        double ty = y + r.Y + 3 * _u;
        if (r.Url != null)   // a link: underlined, brighter with a solid line under the pointer
        {
            var box = new Rect(x + r.X, y + r.Y, r.LinkW, r.H);
            bool on = box.Contains(_mouse);
            _linkHits.Add((box, r.Url));
            var lit = on ? Mix(r.Fg, Colors.White, 0.45) : r.Fg;
            var ft = r.Ft ?? Text(r.Text, r.Face, r.Size, r.Fg);
            double uy = ty + ft.Baseline + 1.5 * _u;
            dc.DrawRectangle(B(on ? lit : WithA(r.Fg, 153)), null, new Rect(box.X, uy, r.LinkW, on ? Math.Max(1.5 * _u, 1) : 1 / _dpi));
            if (on)
            {
                dc.DrawText(Text(r.Url, r.Face, r.Size, lit), new Point(box.X, ty));
                if (r.Text.Length > r.Url.Length)
                    dc.DrawText(Text(r.Text[r.Url.Length..], r.Face, r.Size, r.Fg), new Point(box.X + r.LinkW, ty));
                return;
            }
        }
        if (r.Ft != null)
        {
            dc.DrawText(r.Ft, new Point(x + r.X, ty));
        }
        else if (r.Fx == FxPulse)
        {
            double t = 0.5 + 0.5 * Math.Sin(Now / 1000.0 * 3.6);
            dc.DrawText(Text(r.Text, r.Face, r.Size, Mix(Mix(r.Fg, Ncol(Nc.PanelBg), 0.5), r.Fg, t)), new Point(x + r.X, ty));
        }
        else   // shimmer: a glint sweeps across, letter by letter
        {
            double pos = (Now / 1400.0 % 1.8) * (r.W + 60 * _u) - 30 * _u, cx = x + r.X;
            foreach (var rune in r.Text.EnumerateRunes())
            {
                string ch = rune.ToString();
                double cw = TextW(ch, r.Face, r.Size);
                double glint = 1 - Math.Clamp(Math.Abs(cx + cw / 2 - (x + r.X) - pos) / (24 * _u), 0, 1);
                dc.DrawText(Text(ch, r.Face, r.Size, Mix(r.Fg, Colors.White, glint * 0.85)), new Point(cx, ty));
                cx += cw;
            }
        }
    }

    /// <summary>The news panel under the header (hdrBottom), the stats strip under it, above the status bar.</summary>
    private void DrawNews(DrawingContext dc, double w, double h, double hdrBottom)
    {
        double u = _u, statsH = _stats.Count > 0 ? _stats.Count * StatH * u + 10 * u : 0;
        double x = 14 * u, pw = w - 28 * u, y = hdrBottom + 14 * u;
        double bottom = h - StatusHs * u - 8 * u - statsH - (statsH > 0 ? 8 * u : 0);
        if (bottom - y < 80 * u) y = Math.Max(bottom - 80 * u, 14 * u);   // a tall header: the panel still gets room
        double ph = Math.Max(bottom - y, 1);
        var panel = new Rect(x, y, pw, ph);
        double rr = 8 * u;   // the stats strip's
        Color bg = Ncol(Nc.PanelBg);
        Panel(dc, panel, bg, Ncol(Nc.Border), 8.0 / 6);   // the sysop's box style, as the menu's box

        // the inside, scrolled smoothly; a thin bar on the right when it doesn't all fit
        double ix = x + 24 * u, iw = Math.Max(pw - 58 * u, 1), iy = y + 22 * u, ih = Math.Max(ph - 40 * u, 1);
        if (Math.Abs(_newsLaidW - iw) > 0.5 || _newsLaidU != u) LayoutNews(iw);
        _viewH = ih;
        _scrollMax = Math.Max(_newsH - ih, 0);
        _scrollTo = Math.Clamp(_scrollTo, 0, _scrollMax);
        _scroll += (_scrollTo - _scroll) * 0.35;
        if (Math.Abs(_scrollTo - _scroll) < 0.5) _scroll = _scrollTo;
        dc.PushClip(new RectangleGeometry(new Rect(x + 2 * u, iy - 6 * u, pw - 4 * u, ih + 12 * u)));
        double oy = iy - _scroll;
        _linkHits.Clear();
        foreach (var r in _newsRuns)
            if (oy + r.Y + r.H >= iy - 6 * u && oy + r.Y <= iy + ih + 6 * u)
                DrawNewsRun(dc, r, ix, oy);
        if (_scroll < _scrollMax - 1)   // more below: the text fades into the panel
            for (int k = 0; k < 16; k++)
                dc.DrawRectangle(B(WithA(bg, (byte)(k * 15))), null, new Rect(x + 2 * u, iy + ih - 26 * u + k * 2 * u, pw - 4 * u, 2 * u));
        if (_scroll > 1)
            for (int k = 0; k < 8; k++)
                dc.DrawRectangle(B(WithA(bg, (byte)(240 - k * 30))), null, new Rect(x + 2 * u, iy - 6 * u + k * 2 * u, pw - 4 * u, 2 * u));
        dc.Pop();
        if (_scrollMax > 0)
        {
            double th = Math.Clamp(ih * ih / (ih + _scrollMax), Math.Min(24 * u, ih), ih), ty = iy + (ih - th) * (_scroll / _scrollMax);
            dc.DrawRoundedRectangle(B(WithA(Ncol(Nc.Border), 50)), null, new Rect(x + pw - 16 * u, iy, 4 * u, ih), 2 * u, 2 * u);
            dc.DrawRoundedRectangle(B(WithA(Ncol(Nc.Border), 220)), null, new Rect(x + pw - 16 * u, ty, 4 * u, th), 2 * u, 2 * u);
        }
        if (_head.Title.Length > 0)   // the title on the top border, the border cut under it
        {
            var t = Text(_head.Title, UiBold, 17, Ncol(Nc.Title));
            double tx = x + 20 * u;
            dc.DrawRectangle(B(bg), null, new Rect(tx - 8 * u, y - 2 * u, t.Width + 16 * u, 4 * u));
            dc.DrawText(t, new Point(tx, y - t.Height / 2));
        }
        if (_foot.Length > 0)   // "Enter continues" on the bottom border, right
        {
            var t = Text(_foot, Ui, 13, Ncol(Nc.Foot));
            double tx = x + pw - t.Width - 22 * u;
            dc.DrawRectangle(B(bg), null, new Rect(tx - 6 * u, y + ph - 2 * u, t.Width + 12 * u, 4 * u));
            dc.DrawText(t, new Point(tx, y + ph - t.Height / 2));
        }
        double fade = FadeIn;
        if (fade < 1) dc.DrawRectangle(B(WithA(bg, (byte)(255 * (1 - fade)))), null, panel);
        if (statsH > 0)   // the stats bar: a strip of its own under the panel
        {
            double sy = bottom + 8 * u;
            var sp = new Pen(B(WithA(Ncol(Nc.Border), 120)), 1 * u);
            sp.Freeze();
            dc.DrawRoundedRectangle(B(bg), sp, new Rect(x, sy, pw, statsH), rr, rr);
            for (int r = 0; r < _stats.Count; r++) DrawStatsRow(dc, _stats[r], x + pw / 2, sy + 5 * u + r * StatH * u);
        }
    }

    /// <summary>One row of the stats bar, centered on cx: values bold and bright, labels in the accent, a small
    /// square between parts.</summary>
    private void DrawStatsRow(DrawingContext dc, NewsStat[] row, double cx, double y)
    {
        double gap = 26 * _u, rh = StatH * _u;
        var parts = new List<(FormattedText? a, FormattedText? b)>();
        double total = 0;
        foreach (var st in row)
        {
            FormattedText? v = st.Value.Length > 0 ? Text(st.Value, UiBold, 13, Ncol(Nc.StatValue)) : null;
            FormattedText? l = st.Label.Length > 0 ? Text(st.Label, Ui, 13, Ncol(Nc.StatLabel)) : null;
            var (a, b) = st.LabelFirst ? (l, v) : (v, l);
            parts.Add((a, b));
            total += (a?.WidthIncludingTrailingWhitespace ?? 0) + (b?.WidthIncludingTrailingWhitespace ?? 0) + (a != null && b != null ? 5 * _u : 0);
        }
        total += gap * Math.Max(parts.Count - 1, 0);
        double x = cx - total / 2;
        for (int k = 0; k < parts.Count; k++)
        {
            if (k > 0)
            {
                dc.DrawRectangle(B(Ncol(Nc.Border)), null, new Rect(x + gap / 2 - 2.5 * _u, y + rh / 2 - 2.5 * _u, 5 * _u, 5 * _u));
                x += gap;
            }
            var (a, b) = parts[k];
            if (a != null) { dc.DrawText(a, new Point(x, y + (rh - a.Height) / 2)); x += a.WidthIncludingTrailingWhitespace; }
            if (a != null && b != null) x += 5 * _u;
            if (b != null) { dc.DrawText(b, new Point(x, y + (rh - b.Height) / 2)); x += b.WidthIncludingTrailingWhitespace; }
        }
    }

    private void DrawHelp(DrawingContext dc, double w, double h)
    {
        string help = Selectable(_sel) ? _items[_sel].Help : "";
        if (help.Length == 0) return;
        var t = Text(help, Ui, 13, Mcol(Mc.MenuHelp));
        t.MaxTextWidth = Math.Max(w - 40 * _u, 1);
        t.MaxLineCount = 1;
        t.Trimming = TextTrimming.CharacterEllipsis;
        double y = h - (StatusHs + HelpH) * _u;
        dc.DrawText(t, new Point((w - t.Width) / 2, y + (HelpH * _u - t.Height) / 2));
    }

    private void DrawStatus(DrawingContext dc, double w, double h)
    {
        double y = h - StatusH * _u, sh = StatusH * _u;
        if (_toast.Length > 0 && DateTime.UtcNow < _toastUntil)   // the text screen's toast: the whole bar, its own colors
        {
            dc.DrawRectangle(B(C(_toastBg)), null, new Rect(0, y, w, sh));
            var tt = Text(_toast, UiBold, 13, C(_toastFg));
            dc.DrawText(tt, new Point(12 * _u, MidY(tt, UiBold, 13, y, sh)));
            return;
        }
        dc.DrawRectangle(B(Mcol(Mc.StatusBg)), null, new Rect(0, y, w, sh));
        var arrow = Text(">", UiBold, 13, Mcol(Mc.Accent));
        dc.DrawText(arrow, new Point(12 * _u, y + (sh - arrow.Height) / 2));
        var title = Text(_head.Title, Ui, 13, Mcol(Mc.StatusText));
        dc.DrawText(title, new Point(12 * _u + arrow.Width + 8 * _u, y + (sh - title.Height) / 2));
        string mins = _minutes != 0xFFFF ? $" · {_minutes}m left" : "";
        var bbs = Text(_bbs, UiBold, 13, Mcol(Mc.BarTitle));
        // the text bar's end (Rainwire's bar.version, "Rainwire"): its letters in the logo's blue-to-purple fade, as
        // the text bar draws them (render/look.go rainwireFade)
        int at = _bbs.IndexOf("Rainwire", StringComparison.Ordinal);
        for (int i = 0; at >= 0 && i < 8; i++)
            bbs.SetForegroundBrush(B(Mix(Color.FromRgb(0x5A, 0xD1, 0xFF), Color.FromRgb(0xA7, 0x8B, 0xFA), i / 7.0)), at + i, 1);
        var right = Text($"node {_node} · {(_clock.Length > 0 ? _clock : "--:--")}{mins} · ", Ui, 13, Mcol(Mc.StatusHint));
        dc.DrawText(bbs, new Point(w - 12 * _u - bbs.Width, y + (sh - bbs.Height) / 2));
        dc.DrawText(right, new Point(w - 12 * _u - bbs.Width - right.WidthIncludingTrailingWhitespace, y + (sh - right.Height) / 2));
    }
}
