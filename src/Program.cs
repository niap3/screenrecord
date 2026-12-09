// ScreenRecord: Win+Shift+R, drag an area (or Enter / a click for the whole
// screen), and it records at the screen's own refresh rate, the way Game Bar
// does: Windows Graphics Capture + the GPU's H.264 encoder (Media Foundation,
// via ScreenRecorderLib). Win+Shift+R again stops; the file goes to
// D:\Screen Recordings. System audio is recorded, the mic is not.
//
// Built with the .NET Framework compiler in Windows (C# 5), because the .NET 10
// SDK's compiler won't start on this Windows build (CET). See build.cmd.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using ScreenRecorderLib;

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    static void Main(string[] args)
    {
        // ScreenRecord.exe --test SECONDS [X Y W H]: records without any UI and exits (for checking the frame rate).
        if (args.Length >= 2 && args[0] == "--test")
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
            int secs = int.Parse(args[1]);
            Rectangle? area = null;
            if (args.Length >= 6) area = new Rectangle(int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]));
            App.TestRun = new KeyValuePair<int, Rectangle?>(secs, area);
            if (Array.IndexOf(args, "--vfr") >= 0) App.Fixed = false;
            if (Array.IndexOf(args, "--dd") >= 0) App.UseDesktopDuplication = true;
            if (Array.IndexOf(args, "--nofrag") >= 0) App.Fragmented = false;
            if (Array.IndexOf(args, "--noframe") >= 0) App.ShowFrame = false;
            if (Array.IndexOf(args, "--anim") >= 0)
            {
                // Redraws every frame, so every recorded frame differs; its own
                // thread, or its endless painting starves the app's timers.
                var t = new Thread(delegate () { Application.Run(new Animation()); });
                t.IsBackground = true;
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }
            Application.Run(new App());
            return;
        }
        bool first;
        using (var mutex = new Mutex(true, "ScreenRecord.WinShiftR", out first))
        {
            if (!first) return;   // already running
            // Real pixels everywhere (the screen is scaled 175%).
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
            Application.EnableVisualStyles();
            Application.Run(new App());
        }
    }
}

sealed class App : ApplicationContext
{
    public static readonly string Folder = @"D:\Screen Recordings";
    static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ScreenRecord.log");

    readonly NotifyIcon tray = new NotifyIcon();
    readonly Icon idleIcon = Dot(Color.FromArgb(150, 150, 155)), recIcon = Dot(Color.FromArgb(235, 52, 52)), busyIcon = Dot(Color.FromArgb(240, 180, 40));
    readonly HotkeyWindow hotkey;
    /// The recorder's events come on its own threads; this hops them to the
    /// UI thread (the clipboard and the windows only work there).
    readonly Control invoker = new Control();
    void OnUi(MethodInvoker work) { try { invoker.BeginInvoke(work); } catch (Exception ex) { Log("ui: " + ex.Message); } }
    Recorder recorder;
    RecordingFrame frame;
    Selector selector;
    string lastFile;
    bool finishing;
    public static KeyValuePair<int, Rectangle?>? TestRun;
    public static bool Fixed = true;
    public static bool UseDesktopDuplication = false;
    public static bool Fragmented = true;
    public static bool ShowFrame = true;

    public App()
    {
        var force = invoker.Handle;   // its window lives on this (the UI) thread
        Directory.CreateDirectory(Folder);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Record   (Win+Shift+R)", null, delegate { Toggle(); });
        menu.Items.Add("Open recordings folder", null, delegate { Process.Start("explorer.exe", "\"" + Folder + "\""); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, delegate { Quit(); });
        tray.ContextMenuStrip = menu;
        tray.Icon = idleIcon;
        tray.Text = "ScreenRecord: Win+Shift+R";
        tray.Visible = true;
        tray.DoubleClick += delegate { Process.Start("explorer.exe", "\"" + Folder + "\""); };
        tray.BalloonTipClicked += delegate
        {
            if (lastFile != null && File.Exists(lastFile)) Process.Start("explorer.exe", "/select,\"" + lastFile + "\"");
        };

        hotkey = new HotkeyWindow();
        hotkey.Pressed += delegate { Toggle(); };
        if (TestRun.HasValue)
        {
            var run = TestRun.Value;
            var go = new System.Windows.Forms.Timer { Interval = 300 };
            go.Tick += delegate
            {
                go.Stop();
                Start(run.Value ?? Screen.PrimaryScreen.Bounds);
                var stop = new System.Windows.Forms.Timer { Interval = run.Key * 1000 };
                stop.Tick += delegate { stop.Stop(); Stop(); };
                stop.Start();
            };
            go.Start();
            return;
        }
        if (!hotkey.Registered)
            Balloon("Win+Shift+R is taken", "Another app has that shortcut. Use the tray icon's Record instead.", ToolTipIcon.Warning);
    }

    void Toggle()
    {
        if (finishing) return;
        if (selector != null) { selector.Close(); return; }   // pressed again while choosing: cancel
        if (recorder != null) { Stop(); return; }
        selector = new Selector();
        selector.FormClosed += delegate
        {
            var chosen = selector.Chosen;
            selector = null;
            if (chosen.HasValue)
            {
                // Let the dimmed screen leave the screen before the first frame.
                var t = new System.Windows.Forms.Timer { Interval = 180 };
                t.Tick += delegate { t.Stop(); t.Dispose(); Start(chosen.Value); };
                t.Start();
            }
        };
        selector.Show();
        selector.Activate();
    }

    void Start(Rectangle area)
    {
        try
        {
            var screen = Screen.FromRectangle(area);
            area.Intersect(screen.Bounds);
            // H.264 needs even sizes.
            area.Width &= ~1; area.Height &= ~1;
            if (area.Width < 16 || area.Height < 16) return;
            var rel = new Rectangle(area.X - screen.Bounds.X, area.Y - screen.Bounds.Y, area.Width, area.Height);
            int hz = RefreshRate(screen.DeviceName);

            var source = new DisplayRecordingSource(screen.DeviceName);
            source.RecorderApi = UseDesktopDuplication ? RecorderApi.DesktopDuplication : RecorderApi.WindowsGraphicsCapture;
            source.IsCursorCaptureEnabled = true;
            source.IsBorderRequired = false;
            if (rel.Size != screen.Bounds.Size) source.SourceRect = new ScreenRect(rel.X, rel.Y, rel.Width, rel.Height);

            var options = new RecorderOptions();
            options.SourceOptions = new SourceOptions();
            options.SourceOptions.RecordingSources = new List<RecordingSourceBase> { source };
            options.OutputOptions = new OutputOptions
            {
                RecorderMode = RecorderMode.Video,
                OutputFrameSize = new ScreenSize(rel.Width, rel.Height),
                Stretch = StretchMode.None,
            };
            options.VideoEncoderOptions = new VideoEncoderOptions
            {
                Framerate = hz,
                IsFixedFramerate = Fixed,          // every refresh is a frame: the screen's exact rate, on real time
                IsFragmentedMp4Enabled = Fragmented,     // a crash or power cut mid-recording still leaves a playable file
                IsHardwareEncodingEnabled = true,
                Quality = 80,
                Encoder = new H264VideoEncoder { BitrateMode = H264BitrateControlMode.Quality, EncoderProfile = H264Profile.High },
            };
            // What you hear (the default speakers), no mic. No speakers: no sound track.
            RecordableAudioLoopbackDevice speakers = null;
            foreach (var d in Recorder.GetSystemAudioLoopbackDevices()) if (speakers == null || d.IsDefaultDevice) speakers = d;
            options.AudioOptions = new AudioOptions { IsAudioEnabled = speakers != null, Bitrate = AudioBitrate.bitrate_192kbps, Channels = AudioChannels.Stereo };
            options.AudioOptions.AudioSources = new List<AudioSourceBase>();
            if (speakers != null) options.AudioOptions.AudioSources.Add(speakers);
            options.MouseOptions = new MouseOptions { IsMousePointerEnabled = true };

            recorder = Recorder.CreateRecorder(options);
            recorder.OnRecordingComplete += (s, e) => OnUi(delegate { Done(e.FilePath, null); });
            recorder.OnRecordingFailed += (s, e) => OnUi(delegate { Done(e.FilePath, e.Error); });
            // The encoder takes about a second to start: the red frame and icon
            // appear once frames are really being recorded.
            int fps = hz;
            Rectangle shown = area;
            recorder.OnStatusChanged += (s, e) =>
            {
                Log("status " + e.Status);
                if (e.Status != RecorderStatus.Recording) return;
                OnUi(delegate
                {
                    if (recorder == null || finishing) return;
                    if (frame != null) frame.Live();
                    tray.Icon = recIcon;
                    tray.Text = "Recording " + shown.Width + "×" + shown.Height + " at " + fps + " fps. Win+Shift+R to stop";
                });
            };

            string name = "Screen Recording " + DateTime.Now.ToString("yyyy-MM-dd 'at' HH.mm.ss") + ".mp4";
            // The frame opens BEFORE recording starts (amber), then turns red: a
            // capture-excluded window opened mid-recording made Stop() hang ~17s.
            if (ShowFrame) { frame = new RecordingFrame(area); frame.Show(); }
            tray.Icon = busyIcon;
            tray.Text = "Starting…";
            recorder.Record(Path.Combine(Folder, name));
            Log("start " + area + " " + hz + "fps " + screen.DeviceName);
        }
        catch (Exception ex)
        {
            Done(null, ex.Message);
        }
    }

    void Stop()
    {
        Log("stop requested");
        finishing = true;
        tray.Icon = busyIcon;
        tray.Text = "Saving…";
        if (frame != null) { frame.Close(); frame = null; }
        try { recorder.Stop(); Log("Stop() returned"); } catch (Exception ex) { Done(null, ex.Message); }
    }

    void Done(string path, string error)
    {
        if (frame != null) { frame.Close(); frame = null; }
        if (recorder != null) { try { recorder.Dispose(); } catch { } recorder = null; }
        finishing = false;
        tray.Icon = idleIcon;
        tray.Text = "ScreenRecord: Win+Shift+R";
        if (error != null)
        {
            Log("failed: " + error);
            if (TestRun.HasValue) { Quit(); return; }
            Balloon("Recording failed", error, ToolTipIcon.Error);
            return;
        }
        lastFile = path;
        Log("saved " + path);
        // On the clipboard as a file, the way Explorer's Copy puts it: Ctrl+V
        // pastes the video itself into a chat, an email or a folder.
        bool copied = false;
        try
        {
            var files = new System.Collections.Specialized.StringCollection();
            files.Add(path);
            var data = new DataObject();
            data.SetFileDropList(files);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1)));   // copy, not move
            Clipboard.SetDataObject(data, true, 5, 100);
            copied = true;
        }
        catch (Exception ex) { Log("clipboard: " + ex.Message); }
        if (TestRun.HasValue) { Quit(); return; }
        Balloon(copied ? "Copied: paste it anywhere" : "Saved", Path.GetFileName(path) + "\nClick to show it in its folder.", ToolTipIcon.None);
    }

    void Balloon(string title, string text, ToolTipIcon icon)
    {
        tray.BalloonTipTitle = title;
        tray.BalloonTipText = text;
        tray.BalloonTipIcon = icon;
        tray.ShowBalloonTip(4000);
    }

    void Quit()
    {
        if (recorder != null) { try { recorder.Stop(); } catch { } }
        hotkey.Dispose();
        tray.Visible = false;
        ExitThread();
    }

    static void Log(string line)
    {
        try { File.AppendAllText(LogPath, DateTime.Now.ToString("s") + " " + line + Environment.NewLine); } catch { }
    }

    static Icon Dot(Color c)
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var ring = new SolidBrush(Color.White)) g.FillEllipse(ring, 3, 3, 26, 26);
            using (var fill = new SolidBrush(c)) g.FillEllipse(fill, 6, 6, 20, 20);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    // ── The monitor's refresh rate ───────────────────────────────────────────
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);

    static int RefreshRate(string device)
    {
        var dm = new DEVMODE();
        dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        if (EnumDisplaySettings(device, -1, ref dm) && dm.dmDisplayFrequency > 1) return dm.dmDisplayFrequency;
        return 60;
    }
}

/// The global shortcut: Win+Shift+R.
sealed class HotkeyWindow : NativeWindow, IDisposable
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    const uint MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    public event EventHandler Pressed;
    public readonly bool Registered;

    public HotkeyWindow()
    {
        CreateHandle(new CreateParams());
        Registered = RegisterHotKey(Handle, 1, MOD_WIN | MOD_SHIFT | MOD_NOREPEAT, (uint)Keys.R);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && Pressed != null) Pressed(this, EventArgs.Empty);   // WM_HOTKEY
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        UnregisterHotKey(Handle, 1);
        DestroyHandle();
    }
}

/// The screen, frozen and dimmed: drag a box to record it; Enter, or a click
/// without dragging, records the whole screen; Esc cancels.
sealed class Selector : Form
{
    public Rectangle? Chosen;
    readonly Bitmap shot;
    readonly Rectangle virt = SystemInformation.VirtualScreen;
    Point? from;
    Rectangle box;

    public Selector()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = virt;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        shot = new Bitmap(virt.Width, virt.Height);
        using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(virt.Location, Point.Empty, virt.Size);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.DrawImageUnscaled(shot, 0, 0);
        using (var dim = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillRectangle(dim, ClientRectangle);
        if (box.Width > 0 && box.Height > 0)
        {
            g.DrawImage(shot, box, box, GraphicsUnit.Pixel);
            using (var pen = new Pen(Color.White, 2)) g.DrawRectangle(pen, box.X, box.Y, box.Width - 1, box.Height - 1);
            Label(g, (box.Width & ~1) + " × " + (box.Height & ~1), new Point(box.X, Math.Max(0, box.Y - 34)));
        }
        else
        {
            var primary = Screen.PrimaryScreen.Bounds;
            Label(g, "Drag to record an area  ·  Enter or click for the whole screen  ·  Esc to cancel",
                new Point(primary.X - virt.X + 24, primary.Y - virt.Y + 24));
        }
    }

    static void Label(Graphics g, string text, Point at)
    {
        using (var font = new Font("Segoe UI", 10f, FontStyle.Bold))
        {
            var size = g.MeasureString(text, font);
            var r = new RectangleF(at.X, at.Y, size.Width + 16, size.Height + 8);
            using (var bg = new SolidBrush(Color.FromArgb(200, 20, 20, 22))) g.FillRectangle(bg, r);
            g.DrawString(text, font, Brushes.White, r.X + 8, r.Y + 4);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) from = e.Location;
        else Close();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!from.HasValue) return;
        var a = from.Value;
        box = Rectangle.FromLTRB(Math.Min(a.X, e.X), Math.Min(a.Y, e.Y), Math.Max(a.X, e.X), Math.Max(a.Y, e.Y));
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!from.HasValue) return;
        from = null;
        if (box.Width < 8 || box.Height < 8)
            Chosen = Screen.FromPoint(Cursor.Position).Bounds;   // a click: that whole screen
        else
            Chosen = new Rectangle(box.X + virt.X, box.Y + virt.Y, box.Width, box.Height);
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        else if (e.KeyCode == Keys.Enter) { Chosen = Screen.FromPoint(Cursor.Position).Bounds; Close(); }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        shot.Dispose();
        base.OnFormClosed(e);
    }
}

/// A thin red frame round what's being recorded. Clicks go through it, and it
/// is left out of the capture (WDA_EXCLUDEFROMCAPTURE), so it never shows in
/// the video.
sealed class RecordingFrame : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    const int Pad = 3;
    Color color = Color.FromArgb(240, 180, 40);   // amber while the encoder starts

    /// Recording for real: red.
    public void Live() { color = Color.FromArgb(235, 52, 52); Invalidate(); }

    public RecordingFrame(Rectangle area)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Rectangle.Inflate(area, Pad, Pad);
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x20 | 0x80000 | 0x80 | 0x08000000;   // transparent, layered, tool window, no activate
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, 0x11);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using (var pen = new Pen(color, 2))
        {
            // Just outside the recorded area, or along the screen's edge when it's the whole screen.
            var screen = Screen.FromRectangle(Bounds).Bounds;
            var r = Rectangle.Intersect(new Rectangle(1, 1, Width - 2, Height - 2),
                new Rectangle(screen.X - Left + 1, screen.Y - Top + 1, screen.Width - 2, screen.Height - 2));
            e.Graphics.DrawRectangle(pen, r);
        }
    }
}

/// Test only (--anim): a window that redraws continuously (a moving bar and a
/// counter), so a recording of it should have a new picture in every frame.
sealed class Animation : Form
{
    readonly Stopwatch clock = Stopwatch.StartNew();
    int n;
    public Animation()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(200, 200, 900, 500);
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.Black;
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    [DllImport("winmm.dll")] static extern int timeBeginPeriod(int ms);
    double next;
    protected override void OnPaint(PaintEventArgs e)
    {
        if (next == 0) { timeBeginPeriod(1); next = clock.Elapsed.TotalMilliseconds; }
        next += 1000.0 / 60;
        int wait = (int)(next - clock.Elapsed.TotalMilliseconds);
        if (wait > 0) Thread.Sleep(wait);
        n++;
        double t = clock.Elapsed.TotalSeconds;
        int x = (int)((t * 600) % (Width - 60));
        e.Graphics.FillRectangle(Brushes.White, x, 0, 60, Height);
        using (var f = new Font("Consolas", 40f)) e.Graphics.DrawString(n.ToString() + "  " + t.ToString("0.000"), f, Brushes.Red, 20, 20);
        Invalidate();
    }
}
