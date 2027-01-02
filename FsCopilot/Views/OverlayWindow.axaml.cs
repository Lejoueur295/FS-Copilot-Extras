using System.Runtime.InteropServices;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

namespace FsCopilot.Views;

// Small always-on-top status box: who has control, ping/loss, Take Control.
// Any side or corner resizes it. The content takes the arrangement that gives the biggest text in that shape.
public partial class OverlayWindow : Window
{
    private const uint NoActivate = 0x08000000, ToolWindow = 0x00000080;   // WS_EX_*
    private const double Edge = 7, Readable = 0.85, Better = 1.08;
    internal const double LeastWidth = 140, LeastHeight = 26;

    internal enum Shape { Row, Line, Column, Short }

    [Flags]
    internal enum Side { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8, Whole = 16 }

    private readonly Settings _settings;
    private readonly DispatcherTimer _save;
    private bool _placed;

    internal Shape Now { get; private set; } = Shape.Row;

    public OverlayWindow() : this(new Settings()) { }

    public OverlayWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        Width = Fit(settings.OverlayWidth, LeastWidth);
        Height = Fit(settings.OverlayHeight, LeastHeight);
        Arrange(Now);

        // NOACTIVATE: a click here must not take focus (keyboard, yoke) from the sim.
        if (OperatingSystem.IsWindows())
        {
            Win32Properties.AddWindowStylesCallback(this, (style, ex) => (style, ex | NoActivate | ToolWindow));
            Win32Properties.AddWndProcHookCallback(this, Hook);
        }

        // A drag is a hundred moves, one write is enough.
        _save = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _save.Tick += (_, _) => Save();

        Activated += (_, _) => GiveBack();
        PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            // Moving is done here too: BeginMoveDrag activates the window.
            Pull(Pointer(e), At(e.GetPosition(this)) is var side and not Side.None ? side : Side.Whole);
            e.Pointer.Capture(this);
            e.Handled = true;
        };
        PointerMoved += (_, e) =>
        {
            if (_pulled != Side.None) PullTo(Pointer(e));
            else Cursor = new Cursor(Look(At(e.GetPosition(this))));
        };
        PointerReleased += (_, _) => LetGo();
        PointerCaptureLost += (_, _) => LetGo();

        SizeChanged += (_, _) => { Choose(); ArrangeQuestion(); };
        AskText.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) ArrangeQuestion(); };
        Who.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Choose(); };
        Link.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Choose(); };
        Take.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) Choose(); };
        Opened += (_, _) => { Place(); Choose(); };
        PositionChanged += (_, _) => { if (_placed) Remember(); };
        Closed += (_, _) => { if (_save.IsEnabled) Save(); };
    }

    private static double Fit(double size, double least) => double.IsFinite(size) ? Math.Clamp(size, least, 4000) : least;

    // ---- Content ----

    private void Arrange(Shape shape)
    {
        Now = shape;
        void Cell(Control c, int row, int column, int rows = 1, int columns = 1)
        {
            Grid.SetRow(c, row);
            Grid.SetColumn(c, column);
            Grid.SetRowSpan(c, rows);
            Grid.SetColumnSpan(c, columns);
        }
        var column = shape == Shape.Column;
        Link.IsVisible = shape != Shape.Short;
        Link.HorizontalAlignment = column ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        Link.TextAlignment = column ? Avalonia.Media.TextAlignment.Center : Avalonia.Media.TextAlignment.Left;
        Link.Margin = new Thickness(shape == Shape.Line ? 10 : 0, 0, 0, 0);
        Take.Margin = column ? new Thickness(0, 5, 0, 0) : new Thickness(10, 0, 0, 0);
        switch (shape)
        {
            case Shape.Row:
                Cell(Dot, 0, 0, rows: 2); Cell(Who, 0, 1); Cell(Link, 1, 1); Cell(Take, 0, 2, rows: 2);
                break;
            case Shape.Column:
                Cell(Dot, 0, 0); Cell(Who, 0, 1); Cell(Link, 1, 0, columns: 2); Cell(Take, 2, 0, columns: 2);
                break;
            default:
                Cell(Dot, 0, 0); Cell(Who, 0, 1); Cell(Link, 0, 2); Cell(Take, 0, 3);
                break;
        }
    }

    private double Zoom(Shape shape)
    {
        Arrange(shape);
        Body.Measure(Size.Infinity);
        var (need, room) = (Body.DesiredSize, new Size(Math.Max(1, Width - 22), Math.Max(1, Height - 8)));
        return need.Width <= 0 || need.Height <= 0 ? 1 : Math.Min(room.Width / need.Width, room.Height / need.Height);
    }

    // The question next to its buttons or above them, whichever gets bigger.
    private void ArrangeQuestion()
    {
        double Zoom(bool under)
        {
            Grid.SetRow(AskButtons, under ? 1 : 0);
            Grid.SetColumn(AskButtons, under ? 0 : 1);
            AskButtons.Margin = under ? new Thickness(0, 5, 0, 0) : new Thickness(10, 0, 0, 0);
            AskBody.Measure(Size.Infinity);
            var need = AskBody.DesiredSize;
            return need.Width <= 0 || need.Height <= 0 ? 1 : Math.Min(Math.Max(1, Width - 22) / need.Width, Math.Max(1, Height - 8) / need.Height);
        }
        var (beside, under) = (Zoom(false), Zoom(true));
        if (beside >= under) Zoom(false);
        AskBody.InvalidateMeasure();
        AskBox.InvalidateMeasure();
    }

    private bool _choosing;

    private void Choose()
    {
        if (_choosing) return;
        _choosing = true;
        var was = Now;
        var zooms = Enum.GetValues<Shape>().ToDictionary(s => s, Zoom);
        // The ping line goes only when it would make everything too small to read.
        var full = zooms.Where(z => z.Key != Shape.Short).MaxBy(z => z.Value);
        var best = full.Value < Readable && zooms[Shape.Short] > full.Value ? Shape.Short : full.Key;
        // A digit more in the ping must not make it jump between two that fit about as well.
        if (was != Shape.Short && best != Shape.Short && zooms[best] < zooms[was] * Better) best = was;
        Arrange(best);
        // Measured several times above: lay out the one that stays.
        Body.InvalidateMeasure();
        Box.InvalidateMeasure();
        _choosing = false;
    }

    // ---- Size ----

    internal Side At(Point p) =>
        (p.X < Edge ? Side.Left : p.X > Width - Edge ? Side.Right : Side.None) |
        (p.Y < Edge ? Side.Top : p.Y > Height - Edge ? Side.Bottom : Side.None);

    private static StandardCursorType Look(Side side) => side switch
    {
        Side.None => StandardCursorType.Arrow,
        Side.Left or Side.Right => StandardCursorType.SizeWestEast,
        Side.Top or Side.Bottom => StandardCursorType.SizeNorthSouth,
        Side.Left | Side.Top => StandardCursorType.TopLeftCorner,
        Side.Right | Side.Top => StandardCursorType.TopRightCorner,
        Side.Left | Side.Bottom => StandardCursorType.BottomLeftCorner,
        _ => StandardCursorType.BottomRightCorner
    };

    private Side _pulled;
    private (PixelPoint Mouse, PixelPoint Window, double Width, double Height) _from;

    internal void Pull(PixelPoint mouse, Side side)
    {
        _from = (mouse, Position, Width, Height);
        _pulled = side;
    }

    // The side across stays where it is.
    internal void PullTo(PixelPoint mouse)
    {
        if (_pulled == Side.Whole)
        {
            Position = new PixelPoint(_from.Window.X + mouse.X - _from.Mouse.X, _from.Window.Y + mouse.Y - _from.Mouse.Y);
            return;
        }
        var zoom = DesktopScaling;
        var (dx, dy) = ((mouse.X - _from.Mouse.X) / zoom, (mouse.Y - _from.Mouse.Y) / zoom);
        var width = Fit(_from.Width + (_pulled.HasFlag(Side.Left) ? -dx : _pulled.HasFlag(Side.Right) ? dx : 0), LeastWidth);
        var height = Fit(_from.Height + (_pulled.HasFlag(Side.Top) ? -dy : _pulled.HasFlag(Side.Bottom) ? dy : 0), LeastHeight);
        var x = _from.Window.X + (_pulled.HasFlag(Side.Left) ? (int)Math.Round((_from.Width - width) * zoom) : 0);
        var y = _from.Window.Y + (_pulled.HasFlag(Side.Top) ? (int)Math.Round((_from.Height - height) * zoom) : 0);
        (Width, Height) = (width, height);
        Position = new PixelPoint(x, y);
    }

    internal void LetGo()
    {
        if (_pulled == Side.None) return;
        _pulled = Side.None;
        Remember();
    }

    // NOACTIVATE only covers clicks: a resize activates the window too.
    private nint Hook(nint hwnd, uint msg, nint w, nint l, ref bool handled)
    {
        const uint WindowPosChanging = 0x46, MouseActivate = 0x21, LeftDown = 0x201;
        const int FlagsAt = 32, SwpNoActivate = 0x10, MaNoActivate = 3;   // WINDOWPOS.flags on x64
        if (msg == WindowPosChanging)
        {
            Marshal.WriteInt32(l, FlagsAt, Marshal.ReadInt32(l, FlagsAt) | SwpNoActivate);
            handled = true;   // Windows' own answer makes it at least 120 x 39
            return 0;
        }
        if (msg == LeftDown) _hadFocus = GetForegroundWindow();
        if (msg != MouseActivate) return 0;
        handled = true;
        return MaNoActivate;
    }

    // Avalonia calls SetFocus on every press, whatever the styles say. Give it back to whoever had it.
    private nint _hadFocus;

    private void GiveBack()
    {
        if (_hadFocus != 0 && _hadFocus != TryGetPlatformHandle()?.Handle) SetForegroundWindow(_hadFocus);
        _hadFocus = 0;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PixelPoint at);

    // Not from the event: that's relative to the window, which has moved since.
    internal PixelPoint Pointer(PointerEventArgs? e = null) =>
        OperatingSystem.IsWindows() && GetCursorPos(out var at) ? at : this.PointToScreen(e?.GetPosition(this) ?? default);

    // ---- Place ----

    // Last spot, unless that monitor is gone. First time: top right of the main screen.
    private void Place()
    {
        var size = PixelSize.FromSize(new Size(Width, Height), DesktopScaling);
        if (_settings is { OverlayX: { } x, OverlayY: { } y } &&
            Screens.All.Any(s => s.Bounds.Contains(new PixelPoint(x + size.Width / 2, y + size.Height / 2))))
            Position = new PixelPoint(x, y);
        else if ((Screens.Primary ?? Screens.All.FirstOrDefault()) is { } screen)
            Position = new PixelPoint(screen.WorkingArea.Right - size.Width - 20, screen.WorkingArea.Y + 20);
        _placed = true;
    }

    private void Remember()
    {
        (_settings.OverlayX, _settings.OverlayY) = (Position.X, Position.Y);
        (_settings.OverlayWidth, _settings.OverlayHeight) = (Width, Height);
        _save.Stop();
        _save.Start();
    }

    private void Save()
    {
        _save.Stop();
        _settings.Save();
    }
}
