namespace FsCopilot.Tests;

using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using FsCopilot.Simulation;
using FsCopilot.Views;
using Splat;
using Xunit;

// Pictures of every tab of the main window, for a look without the app: FSC_PICTURES=folder. Nothing is started:
// no sim, no network, no bridge.
[Collection("Splat's locator")]
public class WindowPictures
{
    private static readonly List<OverlayWindow> Open = [];
    private static List<OverlayWindow> OverlaysOpen() => Open;

    [Fact]
    public void Every_tab_opens()
    {
        var folder = Environment.GetEnvironmentVariable("FSC_PICTURES");
        Exception? failed = null;
        var headers = new List<string>();
        var ui = new Thread(() =>
        {
            try
            {
                AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
                var settings = new Settings();
                settings.GsxNow.Gate = true;
                // FSC_SIZE: 460x420, to see the window at another size.
                var size = (Environment.GetEnvironmentVariable("FSC_SIZE") ?? "540x840").Split('x').Select(double.Parse).ToArray();
                (settings.WindowWidth, settings.WindowHeight) = (size[0], size[1]);
                settings.GsxNow.Pushback = GsxPush.OwnTugs;
                var tug = new GsxTug();
                var gsx = new GsxSync(new PretendNet(), settings, tug, Path.GetTempFileName(), (_, _) => Observable.Never<object>(),
                    Observable.Never<string>(), () => true, _ => GsxAircraft.None, 1);
                Window.WindowOpenedEvent.AddClassHandler<OverlayWindow>((w, _) => Open.Add(w));
                Window.WindowClosedEvent.AddClassHandler<OverlayWindow>((w, _) => Open.Remove(w));
                Locator.CurrentMutable.RegisterConstant(settings, typeof(Settings));
                Locator.CurrentMutable.RegisterConstant(tug, typeof(GsxTug));
                Locator.CurrentMutable.RegisterConstant(gsx, typeof(GsxSync));
                var window = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Position = new PixelPoint(-4000, 0), ShowInTaskbar = false, ShowActivated = false };
                window.Show();
                // Its last size, or what the screen has room for.
                Assert.True(window.CanResize && window.Width < size[0] + 1 && window.Height < size[1] + 1 && window.Width >= window.MinWidth && window.Height >= window.MinHeight,
                    $"{window.Width} x {window.Height}");   // whole pixels of the screen: up to 1 more
                size = [window.Width, window.Height];
                // FSC_AIRCRAFT: a folder name, to see the tab of that aircraft.
                if (Environment.GetEnvironmentVariable("FSC_AIRCRAFT") is { } plane)
                    typeof(MainWindow).GetMethod("ShowAircraft", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [plane]);
                var tabs = window.FindControl<TabControl>("Tabs")!;
                foreach (var tab in tabs.Items.OfType<TabItem>())
                {
                    tabs.SelectedItem = tab;
                    Dispatcher.UIThread.RunJobs();
                    headers.Add(tab.Header!.ToString()!);
                    if (folder is null) continue;
                    var scroll = (ScrollViewer)tab.Content!;
                    for (var part = 0; part < 3; part++)
                    {
                        scroll.Offset = new Vector(0, part * 600);
                        Dispatcher.UIThread.RunJobs();
                        if (part > 0 && scroll.Offset.Y <= (part - 1) * 600) break;
                        using var picture = new RenderTargetBitmap(new PixelSize((int)size[0], (int)size[1]));
                        picture.Render(window);
                        picture.Save(Path.Combine(folder, $"{tab.Name}{part}.png"));
                    }
                }
                // The overlay goes with the window: left open, it would keep the app running.
                var overlay = window.FindControl<ToggleSwitch>("OverlaySwitch")!;
                overlay.IsChecked = true;
                Assert.True(settings.Overlay);
                var box = Assert.Single(OverlaysOpen());
                Assert.True(box is { Topmost: true, ShowInTaskbar: false, ShowActivated: false });
                box.Pointer();   // asks Windows: threw once
                // Pulled: as much bigger as the mouse went, the side across stays where it is.
                void Settle() { for (var i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); } }
                Settle();
                var (at, z) = (box.Position, box.DesktopScaling);
                var (wide, high) = (box.Width, box.Height);
                box.Pull(at, OverlayWindow.Side.Left | OverlayWindow.Side.Top);
                for (var by = 20; by <= 100; by += 20) { box.PullTo(new PixelPoint(at.X - by, at.Y + by / 10)); Settle(); }
                box.LetGo();
                Assert.Equal((wide + 100 / z, high - 10 / z), (box.Width, box.Height));
                Assert.Equal(new PixelPoint(at.X - 100, at.Y + 10), box.Position);
                box.Pull(at, OverlayWindow.Side.Right);
                box.PullTo(new PixelPoint(at.X - 5000, at.Y + 300));
                Assert.Equal((OverlayWindow.LeastWidth, high - 10 / z), (box.Width, box.Height));
                Assert.Equal(at.X - 100, box.Position.X);
                box.LetGo();
                Assert.Equal((box.Width, box.Height), (settings.OverlayWidth, settings.OverlayHeight));
                // Each shape its own arrangement.
                box.FindControl<TextBlock>("Who")!.Text = "Ben has control";
                (double, double, OverlayWindow.Shape)[] shapes = [(300, 48, OverlayWindow.Shape.Row), (600, 30, OverlayWindow.Shape.Line), (150, 26, OverlayWindow.Shape.Short), (160, 140, OverlayWindow.Shape.Column)];
                foreach (var (w, h, shape) in shapes.Concat(shapes.Reverse()).Concat(shapes))
                {
                    (box.Width, box.Height) = (w, h);
                    Settle();
                    Assert.Equal((w, h, shape), (box.Bounds.Width, box.Bounds.Height, box.Now));
                    // All of it inside the box, the button too.
                    var take = box.FindControl<Button>("Take")!;
                    Assert.True(take.Bounds.Width > 50);
                    var end = take.TranslatePoint(new Point(take.Bounds.Width, take.Bounds.Height), box)!.Value;
                    Assert.True(end.X <= w && end.Y <= h, $"{w}x{h}: button ends at {end}");
                }
                overlay.IsChecked = false;
                Assert.Empty(OverlaysOpen());
                overlay.IsChecked = true;
                window.Close();
                Assert.Empty(OverlaysOpen());
                gsx.Dispose();
            }
            catch (Exception e) { failed = e; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(40)));
        Assert.Null(failed);
        Assert.Equal(["Main", Environment.GetEnvironmentVariable("FSC_AIRCRAFT") is { } p ? MainWindow.AircraftName(p) : "Aircraft", "GSX", "BATC", "Hoppie", "Passengers"], headers);
    }
}
