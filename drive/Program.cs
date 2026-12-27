using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;

namespace Drive;

/// <summary>
/// Starts the app and uses its scrolling capture with real keys and a real mouse, from the shortcut to the
/// picture in the library. For a test machine only: it takes the mouse, the keyboard and the screen.
/// </summary>
internal static class Program
{
    private const int Rows = 120, RowHeight = 36;
    private static string s_root = "", s_only = "";
    private static Process s_app = null!;
    private static int s_failed;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["host", ..]) { Host(); return 0; }
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") { Console.WriteLine("For a test machine only."); return 2; }
        s_only = args.Length > 1 ? args[1] : "";
        s_root = Path.Combine(Path.GetTempPath(), "e2e-data");
        AppPaths paths = AppPaths.CreateForRoot(s_root);
        var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
        AppSettings settings = NewInstallDefaults.Create();
        settings.Hotkeys.CoreShortcutsAsked = true;
        settings.General.Language = "ko-KR";
        store.Save(settings);
        var start = new ProcessStartInfo(args[0]) { UseShellExecute = false };
        start.Environment["MYCAPTURE_DATA_ROOT"] = s_root;
        s_app = Process.Start(start)!;
        Thread.Sleep(9000);
        Console.WriteLine($"{Environment.OSVersion} screen {SystemParameters.PrimaryScreenWidth}x{SystemParameters.PrimaryScreenHeight}, app {(s_app.HasExited ? $"ended {s_app.ExitCode}" : "runs")}, windows: {Describe()}");
        foreach (IntPtr shown in AppWindows()) if (Bounds(shown).Width > 250) PostMessage(shown, 0x0010, IntPtr.Zero, IntPtr.Zero);

        string page = Path.Combine(Path.GetTempPath(), "e2e-page.html");
        File.WriteAllText(page, Page());
        const string edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        string browse = $"--no-first-run --disable-features=msEdgeSidebarV2,msHubApps --user-data-dir=\"{Path.Combine(Path.GetTempPath(), "e2e-edge")}\" --new-window \"file:///{page.Replace('\\', '/')}\"";
        IntPtr browser = Open(edge, browse, "Chrome_WidgetWin_1");
        if (browser != IntPtr.Zero)
        {
            Shot("window", 0);
            Run("key S, click", browser, () => { Key(0x53); Thread.Sleep(700); Shot("after S"); Click(); });
            Run("button, click", browser, () => { PressButton(); Thread.Sleep(700); Shot("after the button"); Move(Middle(browser)); Thread.Sleep(400); Click(); });
            Run("key S, wheel", browser, () => { Key(0x53); Thread.Sleep(500); Wheel(-1); });
            Run("key S, several turns of the wheel", browser, () =>
            {
                Key(0x53);
                Thread.Sleep(500);
                foreach (int notches in new[] { 5, 4, 3 })
                {
                    for (int turned = 0; turned < notches; turned++) { Wheel(-1); Thread.Sleep(50); }
                    Thread.Sleep(150);
                }
            });
            Run("a flick of the wheel", browser, () => { Key(0x53); Thread.Sleep(500); for (int turned = 0; turned < 12; turned++) { Wheel(-1); Thread.Sleep(6); } });
            Run("key S, Enter", browser, () => { Key(0x53); Thread.Sleep(500); Key(0x0D); });
            Run("key S, Enter held down", browser, () => { Key(0x53); Thread.Sleep(500); Hold(0x0D, 1800); });
            Run("key S held down, click", browser, () => { Hold(0x53, 1200); Thread.Sleep(400); Shot("S was held down"); Click(); });
            Run("the shortcut held down, then a drag", browser, () =>
            {
                Key(0x1B);
                Thread.Sleep(700);
                Send(KeyOf(0x11, false));
                Send(KeyOf(0x10, false));
                Send(KeyOf(0x43, false));
                Thread.Sleep(300);
                // The other fingers leave the keyboard first.
                Send(KeyOf(0x10, true));
                Send(KeyOf(0x11, true));
                Hold(0x43, 1000, isDown: true);
                Thread.Sleep(500);
                Shot("the shortcut was held down");
                Drag(Part(browser));
            }, coded: false, size: (618, 370));
            Run("key S, drag", browser, () => { Key(0x53); Thread.Sleep(500); Drag(Part(browser)); }, part: true);
            Run("drag a region, then the last region and S", browser, () =>
            {
                Drag(Part(browser));
                WaitForNew(Pictures().Count, 15);
                Thread.Sleep(2500);
                Shot("the region was captured");
                OpenSelector(browser);
                Key(0xBC);
                Thread.Sleep(600);
                Shot("the last region");
                Key(0x53);
            }, part: true, pictures: 2);
            Run("the last region, S held down", browser, () =>
            {
                Drag(Part(browser));
                WaitForNew(Pictures().Count, 15);
                Thread.Sleep(2500);
                OpenSelector(browser);
                Key(0xBC);
                Thread.Sleep(600);
                Hold(0x53, 1500);
            }, part: true, pictures: 2);
            Run("the mouse moves all the time", browser, () => { Key(0x53); Thread.Sleep(500); Click(); }, moves: true);
            Run("the hand turns the wheel too, a notch at a time", browser, () => { Key(0x53); Thread.Sleep(500); Click(); }, turns: 1);
            Run("the hand turns the wheel too, four notches at a time", browser, () => { Key(0x53); Thread.Sleep(500); Click(); }, turns: 4);
            Run("Enter after a second", browser, () => { Key(0x53); Thread.Sleep(500); Click(); Thread.Sleep(1100); Key(0x0D); }, whole: false);
            Run("Esc after a second", browser, () => { Key(0x53); Thread.Sleep(500); Click(); Thread.Sleep(1100); Key(0x1B); }, pictures: 0);
            Run("and once more", browser, () => { Key(0x53); Thread.Sleep(500); Click(); });
            Close(browser);
        }

        IntPtr table = Open(Environment.ProcessPath!, "host", "HwndWrapper", hidden: true);
        if (table != IntPtr.Zero)
        {
            Run("WPF table", table, () => { Key(0x53); Thread.Sleep(700); Shot("after S"); Click(); }, coded: false);
            Run("WPF table, the mouse moves now and then", table, () => { Key(0x53); Thread.Sleep(500); Click(); }, coded: false, moves: true, pauses: true);
            Close(table);
        }

        IntPtr about = Open("ms-settings:about", "", "ApplicationFrameWindow");
        if (about != IntPtr.Zero)
        {
            Run("Settings", about, () => { Key(0x53); Thread.Sleep(700); Click(); }, coded: false);
            Close(about);
        }

        string text = Path.Combine(Path.GetTempPath(), "e2e-lines.txt");
        File.WriteAllLines(text, Enumerable.Range(1, 200).Select(n => $"{n}. " + Words(n)));
        IntPtr notepad = Open("notepad.exe", $"\"{text}\"", "Notepad");
        if (notepad != IntPtr.Zero)
        {
            Run("Notepad", notepad, () => { Key(0x53); Thread.Sleep(700); Click(); }, coded: false);
            Close(notepad);
        }

        Run("the desktop", IntPtr.Zero, () => { Key(0x53); Thread.Sleep(700); Click(); Thread.Sleep(600); Shot("nothing to scroll"); Key(0x1B); }, pictures: 0);
        Console.WriteLine($"app {(s_app.HasExited ? $"ended {s_app.ExitCode}" : $"runs, {s_app.WorkingSet64 >> 20} MB")}");
        string log = Path.Combine(s_root, "logs", "mycapture.log");
        if (File.Exists(log))
        {
            using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            foreach (string line in reader.ReadToEnd().Split('\n')) if (line.Length > 1) Console.WriteLine("LOG " + line.TrimEnd());
        }

        if (!s_app.HasExited) s_app.Kill();
        Console.WriteLine($"failed: {s_failed}");
        return s_failed == 0 ? 0 : 1;
    }

    /// <summary>Opens the selector over a window, does what it is told, and looks at the picture that comes of it.</summary>
    private static void Run(string name, IntPtr window, Action act, bool part = false, bool coded = true, bool whole = true, int pictures = 1,
        bool moves = false, bool pauses = false, int turns = 0, (int, int)? size = null)
    {
        if (s_only.Length > 0 && !s_only.Split('|').Any(name.Contains)) return;
        Console.WriteLine($"== {name}");
        try
        {
            if (window != IntPtr.Zero)
            {
                SetWindowPos(window, new IntPtr(-1), 20, 10, 960, 700, 0x0040);
                Thread.Sleep(300);
                Move(Middle(window));
                Wheel(200);
                Thread.Sleep(1200);
            }
            else Move((980, 740));

            int before = Pictures().Count;
            string typed = TitleOf(window);
            using var watch = new Watch();
            if (!OpenSelector(window)) { Fail("the selector did not open: " + Describe()); return; }
            using var done = new ManualResetEventSlim();
            act();
            var clock = Stopwatch.StartNew();
            Thread? hand = moves ? new Thread(() => Fidget(window, done, pauses)) : turns > 0 ? new Thread(() => TurnToo(turns, done)) : null;
            hand?.Start();
            if (pictures == 0)
            {
                Thread.Sleep(5000);
                int more = Pictures().Count - before;
                Console.WriteLine($"   {more} pictures, windows: {Describe()} | {watch}");
                if (more != 0) Fail("a picture nobody asked for");
                return;
            }

            Thread.Sleep(900);
            Shot("while it runs");
            string? file = WaitForNew(before + pictures - 1, 90);
            done.Set();
            hand?.Join();
            GetCursorPos(out POINT now);
            if (file is null) { Shot("no picture"); Fail("no picture after 90 s: " + Describe()); return; }
            Console.WriteLine($"   picture after {clock.Elapsed.TotalSeconds:0.0} s, pointer at {now.X},{now.Y} | {watch}");
            Thread.Sleep(1200);
            Shot("the end");
            BitmapSource picture = Load(file);
            Console.WriteLine($"   {picture.PixelWidth}x{picture.PixelHeight}");
            if (coded) Check(picture, whole, part, turns > 0);
            else if (size is { } asked) { if ((picture.PixelWidth, picture.PixelHeight) != asked) Fail($"not the region of {asked}"); }
            else if (picture.PixelHeight < 900) Fail("only the first view");
            // The page puts what is typed into it into its title.
            if (typed.StartsWith("E2E", StringComparison.Ordinal) && TitleOf(window) != typed) Fail($"typed into the page: {TitleOf(window)}");
            Send("picture " + name, picture, 420);
        }
        catch (Exception ex) { Fail(ex.ToString()); }
        finally
        {
            Thread.Sleep(600);
            foreach (IntPtr shown in AppWindows())
                if (Bounds(shown) is { Width: > 600 } big && big.Height > 500) { Key(0x1B); Thread.Sleep(400); break; }
        }
    }

    private static void Fail(string why) { s_failed++; Console.WriteLine("   FAILED " + why); }

    private static bool OpenSelector(IntPtr window)
    {
        if (window != IntPtr.Zero) Move(Middle(window));
        Chord(0x11, 0x10, 0x43);
        for (int wait = 0; wait < 40; wait++)
        {
            Thread.Sleep(100);
            if (AppWindows().Any(w => Bounds(w) is var b && b.Width >= SystemParameters.PrimaryScreenWidth && b.Height >= SystemParameters.PrimaryScreenHeight)) { Thread.Sleep(500); return true; }
        }

        return false;
    }

    // Every row has its number in black and white beside a magenta mark. Rows of the page go 1, 2, 3 …
    private static void Check(BitmapSource picture, bool whole, bool part, bool any)
    {
        int width = picture.PixelWidth, height = picture.PixelHeight;
        var pixels = new int[width * height];
        new FormatConvertedBitmap(picture, PixelFormats.Bgr32, null, 0).CopyPixels(pixels, width * 4, 0);
        int At(int x, int y) => pixels[(y * width) + x] & 0xFFFFFF;
        int mark = -1;
        for (int y = height / 2; y < height && mark < 0; y++) for (int x = 0; x < width - 200; x++) if (At(x, y) == 0xFF00FF && At(x + 5, y) == 0xFF00FF) { mark = x + 3; break; }
        if (mark < 0) { Fail("no row in the picture"); return; }
        var rows = new List<(int Number, int Top, int High)>();
        for (int y = 0; y < height; y++)
        {
            if (At(mark, y) != 0xFF00FF) continue;
            int top = y;
            while (y < height && At(mark, y) == 0xFF00FF) y++;
            int number = 0, middle = (top + y) / 2;
            for (int bit = 0; bit < 8; bit++) if (At(mark + 13 + (bit * 12), middle) == 0) number |= 1 << bit;
            rows.Add((number, top, y - top));
        }

        // Where the capture was ended early, the view ends within a row.
        if (!whole && rows[^1].High != 20) rows.RemoveAt(rows.Count - 1);
        int lit = rows.Count(r => At(width - 60, r.Top + 2) == 0xEEF4FF);
        int last = rows[^1].Number, broken = rows.Count(r => r.High != 20 && r.Top != 0 && r.Top + r.High != height);
        var numbers = rows.Select(r => r.Number).ToList();
        bool isRow = numbers.SequenceEqual(Enumerable.Range(numbers[0], numbers.Count)), isEven = rows.Skip(2).Zip(rows.Skip(1)).All(p => p.First.Top - p.Second.Top == RowHeight || p.Second.Top == 0 || p.Second.High != 20);
        Console.WriteLine($"   rows {numbers[0]}..{last}, {numbers.Count} of them, in order {isRow}, evenly {isEven}, broken {broken}, lit up {lit}");
        if (!isRow || !isEven || broken > 0) Fail("rows are missing or repeated: " + string.Join(' ', numbers));
        if (any) return;
        if (!part && numbers[0] != 1) Fail($"begins at row {numbers[0]}");
        // What is below the region at the end of the page never comes into it.
        if (whole && last < (part ? Rows - 5 : Rows)) Fail($"ends at row {last} of {Rows}");
        if (!whole && last is <= 14 or Rows) Fail("not a part of the page");
    }

    private static string Page()
    {
        var html = new StringBuilder("<!doctype html><meta charset=utf-8><title>E2E</title><style>*{box-sizing:border-box}body{margin:0;font:14px 'Segoe UI'}header{position:sticky;top:0;height:48px;background:#234;color:#fff;padding:13px 20px;z-index:2}nav{position:fixed;left:0;top:48px;bottom:0;width:170px;background:#f3f5f8;padding:12px}nav a{display:block;padding:5px 8px;color:#345}main{margin-left:170px}main div{height:36px;border-bottom:1px solid #e4e4e4;position:relative;padding:8px 12px 0 150px;white-space:nowrap;overflow:hidden}main div:hover{background:#eef4ff}i{position:absolute;top:8px;height:20px;width:12px}button{position:fixed;right:28px;bottom:24px;width:56px;height:56px;border-radius:28px;border:0;background:#0a7;color:#fff;font-size:20px}</style><header>A header that stays</header><nav>");
        for (int n = 1; n <= 14; n++) html.Append($"<a>Section {n}</a>");
        html.Append("</nav><main>");
        for (int n = 1; n <= Rows; n++)
        {
            html.Append("<div><i style='left:12px;width:8px;background:#f0f'></i>");
            for (int bit = 0; bit < 8; bit++) html.Append($"<i style='left:{22 + (bit * 12)}px;background:{((n >> bit & 1) == 1 ? "#000" : "#ddd")}'></i>");
            html.Append($"Row {n}. {Words(n)}</div>");
        }

        return html.Append("</main><button>+</button><script>let keys='';addEventListener('keydown',e=>{if(e.key.length==1||e.key=='Enter'){keys+=e.key;document.title='E2E '+keys}})</script>").ToString();
    }

    private static string Words(int n) => string.Join(' ', Enumerable.Range(0, 4 + (n * 7 % 6)).Select(k => "alpha bravo delta echo golf hotel india kilo lima mike oscar papa quebec romeo sierra tango".Split(' ')[((n * 31) + (k * 17) + (n * k % 5)) % 16]));

    private static void Host()
    {
        var grid = new DataGrid
        {
            IsReadOnly = true, AutoGenerateColumns = true,
            ItemsSource = Enumerable.Range(1, 160).Select(n => new { Number = n, State = n % 3 == 0 ? "Done" : "Open", Text = Words(n), Value = n * 37 % 1000 }).ToArray(),
        };
        var status = new Border { Height = 26, Background = Brushes.WhiteSmoke, Child = new TextBlock { Text = "160 rows", Margin = new Thickness(10, 5, 0, 0) } };
        DockPanel.SetDock(status, Dock.Bottom);
        var dock = new DockPanel();
        dock.Children.Add(status);
        dock.Children.Add(grid);
        new Application().Run(new Window { Title = "A table", Width = 900, Height = 680, Content = dock });
    }

    // Presses the button of the bar as a user does.
    private static void PressButton()
    {
        foreach (IntPtr window in AppWindows())
        {
            AutomationElement? button = AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Concat(AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton)).Cast<AutomationElement>())
                .FirstOrDefault(e => e.Current.Name.Contains("스크롤", StringComparison.Ordinal) && !e.Current.IsOffscreen);
            if (button is null) continue;
            Rect at = button.Current.BoundingRectangle;
            Console.WriteLine($"   button '{button.Current.Name}' at {at}");
            Move(((int)(at.X + (at.Width / 2)), (int)(at.Y + (at.Height / 2))));
            Thread.Sleep(250);
            Click();
            return;
        }

        Fail("no scroll button");
    }

    private static void Fidget(IntPtr window, ManualResetEventSlim done, bool pauses)
    {
        (int x, int y) = Middle(window);
        for (int move = 1; !done.Wait(pauses && move % 12 == 0 ? 1500 : 40); move++) Move((x + (move * 23 % 160) - 80, y + (move * 13 % 90) - 45));
    }

    // A hand that turns the wheel while the capture does so itself.
    private static void TurnToo(int notches, ManualResetEventSlim done)
    {
        while (!done.Wait(800)) for (int turned = 0; turned < notches; turned++) { Wheel(-1); Thread.Sleep(40); }
    }

    // ---- the library
    private static List<string> Pictures() => Directory.Exists(s_root)
        ? [.. Directory.EnumerateFiles(s_root, "original.png", SearchOption.AllDirectories).OrderBy(File.GetCreationTimeUtc)] : [];

    private static string? WaitForNew(int known, int seconds)
    {
        for (int wait = 0; wait < seconds * 5; wait++)
        {
            List<string> all = Pictures();
            if (all.Count > known)
            {
                Thread.Sleep(400);
                return all[^1];
            }

            Thread.Sleep(200);
        }

        return null;
    }

    private static BitmapSource Load(string file)
    {
        using var stream = new MemoryStream(File.ReadAllBytes(file));
        return BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
    }

    // ---- pictures in the log
    private static int s_shots;

    private static void Shot(string name, int wide = 640)
    {
        int width = (int)SystemParameters.PrimaryScreenWidth, height = (int)SystemParameters.PrimaryScreenHeight;
        IntPtr screen = GetDC(IntPtr.Zero), memory = CreateCompatibleDC(screen), bitmap = CreateCompatibleBitmap(screen, width, height), old = SelectObject(memory, bitmap);
        BitBlt(memory, 0, 0, width, height, screen, 0, 0, 0x40CC0020);
        SelectObject(memory, old);
        BitmapSource shot = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(IntPtr.Zero, screen);
        Send(name, shot, wide == 0 ? width : wide);
    }

    private static void Send(string name, BitmapSource image, int wide)
    {
        double scale = Math.Min(1, (double)wide / image.PixelWidth);
        var encoder = new JpegBitmapEncoder { QualityLevel = 62 };
        encoder.Frames.Add(BitmapFrame.Create(new TransformedBitmap(new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0), new ScaleTransform(scale, scale))));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        string data = Convert.ToBase64String(stream.ToArray());
        int number = ++s_shots;
        Console.WriteLine($"   shot {number} {name}");
        for (int at = 0; at < data.Length; at += 6000) Console.WriteLine($"IMG {number} {data.Substring(at, Math.Min(6000, data.Length - at))}");
    }

    // ---- how long the screen and the app keep a user waiting
    private sealed class Watch : IDisposable
    {
        private readonly ManualResetEventSlim _done = new();
        private readonly Thread _app, _desk;
        private double _worstApp, _worstDesk;

        internal Watch()
        {
            _app = new Thread(() =>
            {
                while (!_done.Wait(5))
                    foreach (IntPtr window in AppWindows())
                    {
                        var clock = Stopwatch.StartNew();
                        SendMessageTimeoutW(window, 0, IntPtr.Zero, IntPtr.Zero, 2, 5000, out _);
                        _worstApp = Math.Max(_worstApp, clock.Elapsed.TotalMilliseconds);
                        break;
                    }
            }) { IsBackground = true };
            _desk = new Thread(() =>
            {
                while (!_done.Wait(1))
                {
                    var clock = Stopwatch.StartNew();
                    DwmFlush();
                    _worstDesk = Math.Max(_worstDesk, clock.Elapsed.TotalMilliseconds);
                }
            }) { IsBackground = true };
            _app.Start();
            _desk.Start();
        }

        public void Dispose() { _done.Set(); _app.Join(6000); _desk.Join(6000); }

        public override string ToString() => $"longest wait: app {_worstApp:0} ms, desktop {_worstDesk:0} ms";
    }

    // ---- windows
    private static IntPtr Open(string file, string arguments, string type, bool hidden = false)
    {
        HashSet<IntPtr> before = [.. Windows()];
        Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = !hidden, CreateNoWindow = hidden });
        for (int wait = 0; wait < 100; wait++)
        {
            Thread.Sleep(250);
            IntPtr window = Windows().FirstOrDefault(w => !before.Contains(w) && ClassOf(w).StartsWith(type, StringComparison.Ordinal) && Bounds(w) is { Width: > 300, Height: > 200 } && !AppWindows().Contains(w));
            if (window == IntPtr.Zero) continue;
            Thread.Sleep(5000);
            ShowWindow(window, 9);
            SetWindowPos(window, new IntPtr(-1), 20, 10, 960, 700, 0x0040);
            Thread.Sleep(1500);
            return window;
        }

        Console.WriteLine($"no window of {file}");
        return IntPtr.Zero;
    }

    private static void Close(IntPtr window)
    {
        SetWindowPos(window, new IntPtr(1), 0, 0, 0, 0, 0x0013);
        PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
        Thread.Sleep(1500);
    }

    private static List<IntPtr> Windows()
    {
        var found = new List<IntPtr>();
        EnumWindows((window, _) => { if (IsWindowVisible(window) && (DwmGetWindowAttribute(window, 14, out int cloaked, 4) != 0 || cloaked == 0)) found.Add(window); return true; }, IntPtr.Zero);
        return found;
    }

    private static List<IntPtr> AppWindows() => [.. Windows().Where(w => { GetWindowThreadProcessId(w, out uint id); return id == s_app.Id; })];

    private static string Describe() => string.Join(", ", AppWindows().Select(w => $"{ClassOf(w)[..Math.Min(18, ClassOf(w).Length)]} {Bounds(w)}"));

    private static Rect Bounds(IntPtr window) => GetWindowRect(window, out RECT r) ? new Rect(r.Left, r.Top, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top)) : Rect.Empty;

    private static (int X, int Y) Middle(IntPtr window) { Rect at = Bounds(window); return ((int)(at.X + (at.Width * 0.55)), (int)(at.Y + (at.Height * 0.55))); }

    // Within the rows of the page.
    private static (int Left, int Top, int Right, int Bottom) Part(IntPtr window) { Rect at = Bounds(window); return ((int)at.X + 182, (int)at.Y + 230, (int)at.X + 800, (int)at.Y + 600); }

    private static string ClassOf(IntPtr window)
    {
        var name = new StringBuilder(256);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    private static string TitleOf(IntPtr window)
    {
        var title = new StringBuilder(512);
        if (window != IntPtr.Zero) _ = GetWindowText(window, title, title.Capacity);
        return title.ToString();
    }

    // ---- input
    /// <summary>Holds a key as a hand does: the keyboard repeats it after a moment.</summary>
    private static void Hold(ushort key, int milliseconds, bool isDown = false)
    {
        var held = Stopwatch.StartNew();
        if (!isDown) Send(KeyOf(key, false));
        Thread.Sleep(300);
        while (held.ElapsedMilliseconds < milliseconds) { Send(KeyOf(key, false)); Thread.Sleep(33); }
        Send(KeyOf(key, true));
    }

    private static void Key(ushort key) { Send(KeyOf(key, false)); Thread.Sleep(40); Send(KeyOf(key, true)); }

    private static void Chord(params ushort[] keys)
    {
        foreach (ushort key in keys) { Send(KeyOf(key, false)); Thread.Sleep(25); }
        foreach (ushort key in keys.Reverse()) { Send(KeyOf(key, true)); Thread.Sleep(15); }
    }

    private static void Move((int X, int Y) to)
    {
        int width = (int)SystemParameters.PrimaryScreenWidth, height = (int)SystemParameters.PrimaryScreenHeight;
        Send(new INPUT { Data = new UNION { Mouse = new MOUSEINPUT { X = ((to.X * 65536) + 32768) / width, Y = ((to.Y * 65536) + 32768) / height, Flags = 0x8001 } } });
    }

    private static void Click() { Send(Button(2)); Thread.Sleep(60); Send(Button(4)); }

    private static void Drag((int Left, int Top, int Right, int Bottom) region)
    {
        Move((region.Left, region.Top));
        Thread.Sleep(300);
        Send(Button(2));
        for (int step = 1; step <= 20; step++) { Move((region.Left + ((region.Right - region.Left) * step / 20), region.Top + ((region.Bottom - region.Top) * step / 20))); Thread.Sleep(20); }
        Thread.Sleep(200);
        Send(Button(4));
    }

    // Up for a positive number of notches.
    private static void Wheel(int notches)
    {
        for (int turned = 0; turned < Math.Abs(notches); turned++) { Send(new INPUT { Data = new UNION { Mouse = new MOUSEINPUT { Data = Math.Sign(notches) * 120, Flags = 0x0800 } } }); Thread.Sleep(6); }
    }

    private static INPUT KeyOf(ushort key, bool up) => new() { Type = 1, Data = new UNION { Key = new KEYBDINPUT { Key = key, Scan = (ushort)MapVirtualKeyW(key, 0), Flags = up ? 2u : 0 } } };
    private static INPUT Button(uint flags) => new() { Data = new UNION { Mouse = new MOUSEINPUT { Flags = flags } } };
    private static void Send(INPUT input) => SendInput(1, [input], Marshal.SizeOf<INPUT>());

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr state);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int X, Y, Data; public uint Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort Key, Scan; public uint Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct UNION { [FieldOffset(0)] public MOUSEINPUT Mouse; [FieldOffset(0)] public KEYBDINPUT Key; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint Type; public UNION Data; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT bounds);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint type);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr to, int x, int y, int width, int height, IntPtr from, int fromX, int fromY, uint operation);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
