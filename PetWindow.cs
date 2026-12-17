using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Windows composites the premultiplied image over the user's actual desktop.
// Pixels with zero alpha pass mouse input through to the window underneath.
internal sealed class PetSurface : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPerMeter, YPerMeter;
        public uint Used, Important;
    }
    [StructLayout(LayoutKind.Sequential, Pack=1)]
    private struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr device);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref Header header, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, ref Point location,
        ref Size size, IntPtr source, ref Point origin, uint key, ref Blend blend, uint flags);

    private readonly IntPtr dc, dib, original;
    private readonly Bitmap bitmap;
    private readonly Graphics graphics;
    private Bitmap tileImage, tileAtlas;
    private int tileIndex;
    internal readonly int Side;

    internal PetSurface(int side)
    {
        Side = side;
        var header = new Header { Size=(uint)Marshal.SizeOf(typeof(Header)), Width=side, Height=-side, Planes=1, Bits=32 };
        dc = CreateCompatibleDC(IntPtr.Zero);
        IntPtr bits;
        dib = CreateDIBSection(dc, ref header, 0, out bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || dc == IntPtr.Zero)
        {
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            throw new InvalidOperationException("Could not allocate the desktop pet surface.");
        }
        original = SelectObject(dc, dib);
        bitmap = new Bitmap(side, side, side*4, PixelFormat.Format32bppPArgb, bits);
        graphics = Graphics.FromImage(bitmap);
        graphics.CompositingMode = CompositingMode.SourceCopy;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
    }

    internal void Paint(IntPtr window, Point location, Bitmap atlas, int frame, Rectangle pet, PointF pivot, float angle, float stretch)
    {
        const int tile = 256, columns = 13;
        if (tileImage == null || tileAtlas != atlas || tileIndex != frame)
        {
            // GDI+ filters past the source rectangle when resizing or rotating.
            // Isolate the tile so the filter cannot sample adjacent drawings.
            var source = new Rectangle((frame%columns)*tile, (frame/columns)*tile, tile, tile);
            if (tileImage != null) tileImage.Dispose();
            tileImage = atlas.Clone(source, PixelFormat.Format32bppPArgb);
            tileAtlas = atlas;
            tileIndex = frame;
        }
        bool transformed = angle != 0 || stretch != 0;
        if (pet.Width != Side || pet.Location != Point.Empty || transformed) graphics.Clear(Color.Transparent);
        if (transformed)
        {
            float sy = 1f+stretch, sx = 1f/sy;
            graphics.TranslateTransform(pivot.X,pivot.Y);
            graphics.RotateTransform(angle);
            graphics.ScaleTransform(sx,sy);
            graphics.TranslateTransform(-pivot.X,-pivot.Y);
        }
        graphics.DrawImage(tileImage, pet, new Rectangle(0,0,tile,tile), GraphicsUnit.Pixel);
        if (transformed) graphics.ResetTransform();
        graphics.Flush(FlushIntention.Sync);
        Present(window,location);
    }

    internal void Present(IntPtr window, Point location)
    {
        var origin = Point.Empty;
        var size = new Size(Side,Side);
        var blend = new Blend { Alpha=255, Format=1 };
        if (!UpdateLayeredWindow(window, IntPtr.Zero, ref location, ref size, dc, ref origin, 0, ref blend, 2))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose()
    {
        if (tileImage != null) tileImage.Dispose();
        graphics.Dispose(); bitmap.Dispose();
        SelectObject(dc,original); DeleteObject(dib); DeleteDC(dc);
    }
}

internal enum PetSkin { BlackDog, BorderCollie }

internal sealed class DogAtlas : IDisposable
{
    internal readonly Bitmap Pixels;
    internal readonly int Dog;
    internal DogAtlas(PetSkin skin, int dog)
    {
        Dog = dog;
        string resource = skin == PetSkin.BorderCollie ? "BorderCollieArt.zip" : "OrbArt.zip";
        using (var raw = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
        using (var pack = new ZipArchive(raw, ZipArchiveMode.Read))
        using (var source = pack.GetEntry("dog-" + dog + ".png").Open())
        using (var bytes = new MemoryStream())
        {
            source.CopyTo(bytes);
            bytes.Position = 0;
            using (var png = new Bitmap(bytes))
            {
                Pixels = new Bitmap(png.Width, png.Height, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(Pixels))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImageUnscaled(png,0,0);
                }
            }
        }
    }
    public void Dispose() { Pixels.Dispose(); }
}

internal sealed class PetWindow : Form
{
    private const int FrameMs = 40, FramesPerDog = 91;
    private const int HoverDog = 5, DragDog = 6;
    private const int PeekDog = PoseTransitions.BankCount+2;
    private const int DragHeadX = 128, DragHeadY = 47, PeekHeadX = 102;
    private static readonly PointF HeadGrip = new PointF(DragHeadX/256f, DragHeadY/256f);
    private static readonly int[] Sizes = {96, 128, 192, 256};
    private readonly string prefs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTrayOrb", "pet-position.txt");
    private readonly SessionActivity activity;
    private readonly Timer timer = new Timer { Interval = FrameMs };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Random random = new Random();
    private readonly PoseTransitions transitions = new PoseTransitions();
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly ToolStripMenuItem status = new ToolStripMenuItem { Enabled = false };
    private readonly ToolStripMenuItem sizeMenu = new ToolStripMenuItem("大小");
    private readonly ToolStripMenuItem skinMenu = new ToolStripMenuItem("皮肤");
    private PetSkin skin;
    private DogAtlas currentAtlas, previousAtlas;
    private PetSurface surface;
    private int logicalSide = 128, state = -1, frame = -1, paintedFrame = -1, count;
    private long stateStarted;
    private int gestureDog;
    private long nextIdleAt, gestureStarted = -1;
    private bool automaticGesture, clickRequested, hoverActive;
    private int interactionDog = -1;
    private long interactionStarted;
    private long hoverSince = -1;
    private Point lastHitPoint;
    private bool pressed, dragged;
    private Point pressCursor, dragCursor;
    private PointF pressGrip, dragGrip = HeadGrip, paintedGrip;
    private long pickupStarted;
    private int pickupDuration;
    private bool dragMoving, bottomDocked;
    private Rectangle dragGoal, dragWorkArea;
    // UpdateLayeredWindow moves the native window without refreshing Form.Bounds.
    private Rectangle? windowPlacement, presentedPlacement;
    private long lastDragStep;
    private int motionInset;
    private Point petOffset;
    private double dragX, dragY, speedX, speedY, dragAngle, angularSpeed, dragStretch, stretchSpeed;
    private float paintedAngle, paintedStretch;

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    internal PetWindow(string sessions)
    {
        Text = "Codex 桌面小狗";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        SetStyle(ControlStyles.Opaque, true);
        var primary = Screen.PrimaryScreen;
        var work = primary.WorkingArea;
        int side = PhysicalSize(primary);
        var position = LoadPreferences(new Point(work.Right-side-24, work.Bottom-side-18));
        Place(position, Screen.FromPoint(position));
        menu.Items.Add(status);
        menu.Items.Add("打开 Codex", null, delegate { OpenCodex(); });
        foreach (int value in Sizes)
        {
            int selected = value;
            var item = new ToolStripMenuItem(value + " 像素");
            item.Tag = value;
            item.Click += delegate { SetSize(selected); };
            sizeMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(sizeMenu);
        AddSkinOption(PetSkin.BlackDog, "小黑狗");
        AddSkinOption(PetSkin.BorderCollie, "边牧");
        menu.Items.Add(skinMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出桌面小狗", null, delegate { Close(); });
        menu.Opening += delegate {
            if (!pressed) FinishDragMotion();
            status.Text = state == 4 ? "Codex · 需要你处理" : count == 0 ? "Codex · 空闲" : "Codex · " + count + " 个任务运行中";
            foreach (ToolStripMenuItem item in sizeMenu.DropDownItems) item.Checked = (int)item.Tag == logicalSide;
            foreach (ToolStripMenuItem item in skinMenu.DropDownItems) item.Checked = (PetSkin)item.Tag == skin;
        };
        ContextMenuStrip = menu;
        activity = new SessionActivity(sessions);
        timer.Tick += delegate { PaintFrame(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var cp=base.CreateParams; cp.ExStyle |= 0x08000000 | 0x00080000 | 0x00000080; return cp; }
    }

    protected override void OnShown(EventArgs e) { base.OnShown(e); PaintFrame(); timer.Start(); }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        frame = paintedFrame = -1;
        presentedPlacement = null;
    }
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    private int PhysicalSize(Screen screen)
    {
        var b = screen.Bounds;
        uint x=96, y;
        try
        {
            var monitor = MonitorFromPoint(new Point(b.Left+b.Width/2,b.Top+b.Height/2),2);
            if (GetDpiForMonitor(monitor,0,out x,out y) != 0) x=96;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return Math.Max(1,(int)Math.Round(logicalSide*x/96.0));
    }

    private static PointF KeepInWorkArea(PointF point, Size size, Rectangle work)
    {
        return new PointF(Math.Max(work.Left, Math.Min(work.Right-size.Width, point.X)),
                          Math.Max(work.Top, Math.Min(work.Bottom-size.Height, point.Y)));
    }

    private Size FittedSize(Screen screen, Rectangle work)
    {
        int side = Math.Min(PhysicalSize(screen), Math.Min(work.Width, work.Height));
        return new Size(side, side);
    }

    private void Place(Point point, Screen screen)
    {
        var work = screen.WorkingArea;
        var size = FittedSize(screen, work);
        if (bottomDocked) point.Y = work.Bottom-size.Height;
        var window = new Rectangle(Point.Round(KeepInWorkArea(point, size, work)), size);
        windowPlacement = window;
        petOffset = Point.Empty;
        motionInset = 0;
        if (!IsHandleCreated) Bounds = window;
    }

    private Rectangle WindowPlacement { get { return windowPlacement ?? Bounds; } }

    private Rectangle PetBounds
    {
        get
        {
            var window = WindowPlacement;
            return new Rectangle(window.Left+petOffset.X,window.Top+petOffset.Y,
                                 window.Width-2*motionInset,window.Height-2*motionInset);
        }
    }

    private void SetDragBounds(Rectangle pet, int inset)
    {
        // The transparent margin fits the rotated silhouette. Cursor anchors and
        // saved desktop positions always refer to the pet at its regular size.
        if (inset > 0) inset = Math.Min(inset,(Math.Min(dragWorkArea.Width,dragWorkArea.Height)-pet.Width)/2);
        var window = Rectangle.Inflate(pet,inset,inset);
        window.Location = Point.Round(KeepInWorkArea(window.Location,window.Size,dragWorkArea));
        var offset = new Point(pet.Left-window.Left,pet.Top-window.Top);
        if (petOffset != offset || motionInset != inset) paintedFrame = -1;
        petOffset = offset; motionInset = inset;
        // Commit the new rectangle with the new pixels in UpdateLayeredWindow.
        // Resizing the live window now can expose the previous drag frame.
        windowPlacement = window;
    }

    private Point LoadPreferences(Point position)
    {
        try
        {
            if (!File.Exists(prefs)) return position;
            string[] words = File.ReadAllText(prefs).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            PetSkin savedSkin;
            if (words.Length >= 4 && Enum.TryParse(words[3], out savedSkin) && Enum.IsDefined(typeof(PetSkin), savedSkin))
                skin = savedSkin;
            bottomDocked = words.Length >= 5 && words[4] == "Bottom";

            int x, y, size;
            if (words.Length >= 3 && Int32.TryParse(words[0], out x) && Int32.TryParse(words[1], out y)
                && Int32.TryParse(words[2], out size) && Array.IndexOf(Sizes, size) >= 0)
            {
                logicalSide = size;
                var savedPosition = new Point(x, y);
                foreach (var screen in Screen.AllScreens)
                    if (screen.Bounds.Contains(savedPosition)) return savedPosition;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return position;
    }

    private void SavePreferences()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(prefs));
            string temp = prefs + ".tmp";
            var pet = PetBounds;
            string dock = bottomDocked ? " Bottom" : String.Empty;
            File.WriteAllText(temp, String.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3}{4}", pet.Left,pet.Top,logicalSide,skin,dock));
            if (File.Exists(prefs)) File.Replace(temp,prefs,null); else File.Move(temp,prefs);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private void SetSize(int value)
    {
        var old = PetBounds;
        var screen = Screen.FromRectangle(old);
        logicalSide = value;
        int side = PhysicalSize(screen);
        Place(new Point(old.Left+(old.Width-side)/2,old.Bottom-side),screen);
        PaintFrame(); SavePreferences();
    }

    private void AddSkinOption(PetSkin choice, string label)
    {
        var item = new ToolStripMenuItem(label) { Tag = choice };
        item.Click += delegate {
            if (skin == choice) return;
            skin = choice;
            ClearAtlases();
            paintedFrame = -1;
            PaintFrame();
            SavePreferences();
        };
        skinMenu.DropDownItems.Add(item);
    }

    private void ClearAtlases()
    {
        if (currentAtlas != null) currentAtlas.Dispose();
        if (previousAtlas != null) previousAtlas.Dispose();
        currentAtlas = previousAtlas = null;
    }

    private void StartIdlePause(long now)
    {
        nextIdleAt = now + random.Next(60000, 120001);
    }

    // A moving ear or tail can expose the desktop under a stationary cursor.
    // Keep the hover pose until the pointer actually leaves.
    private void PointerOffDog(Point point)
    {
        if (!WindowPlacement.Contains(point) || point != lastHitPoint)
        {
            hoverSince = -1; hoverActive = false;
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        PointerOffDog(Cursor.Position);
    }

    private bool HoverRequested(int nextState, long now)
    {
        if (nextState != 0 || menu.Visible || bottomDocked || dragMoving || dragged)
        {
            hoverSince = -1;
            hoverActive = false;
            return false;
        }
        Point point = Cursor.Position;
        if (pressed) return hoverActive;
        if (!WindowPlacement.Contains(point) || WindowFromPoint(point) != Handle)
        {
            PointerOffDog(point);
            return hoverActive;
        }
        lastHitPoint = point;
        if (Control.MouseButtons != MouseButtons.None) return false;
        if (hoverSince < 0) hoverSince = now;
        if (now-hoverSince >= 180) hoverActive = true;
        return hoverActive;
    }

    private int SelectFrame(int nextState, long now, bool hover)
    {
        if (state != nextState)
        {
            state = nextState;
            stateStarted = now;
            gestureStarted = -1;
            automaticGesture = false;
            if (state == 0) { gestureDog = 0; StartIdlePause(now); }
        }
        if (gestureStarted >= 0 && now-gestureStarted >= FramesPerDog*FrameMs)
        {
            gestureStarted = -1;
            if (automaticGesture && state == 0) StartIdlePause(now);
            automaticGesture = false;
        }
        bool idleDue = state == 0 && gestureStarted < 0 && now >= nextIdleAt && !pressed && !bottomDocked;
        if (clickRequested || idleDue)
        {
            if (clickRequested && automaticGesture && state == 0) StartIdlePause(now);
            automaticGesture = !clickRequested;
            clickRequested = false;
            gestureDog = random.Next(2);
            gestureStarted = now;
        }
        int interaction = dragged ? DragDog : hover && state == 0 && gestureStarted < 0 ? HoverDog : -1;
        if (interaction != interactionDog)
        {
            interactionDog = interaction;
            interactionStarted = now;
        }
        if (interaction >= 0)
        {
            long age = (now-interactionStarted)/FrameMs;
            int index = interaction == HoverDog ? (int)Math.Min(FramesPerDog-1,age) : (int)(age%FramesPerDog);
            return interaction*FramesPerDog+index;
        }
        if (gestureStarted >= 0) return gestureDog*FramesPerDog + (int)((now-gestureStarted)/FrameMs);
        if (state == 0) return gestureDog*FramesPerDog;
        return state*FramesPerDog + (int)(((now-stateStarted)/FrameMs)%FramesPerDog);
    }

    private static int GazePose(Point cursor, Rectangle bounds, int dog)
    {
        // Eye midpoints in the two original standing drawings, in atlas pixels.
        return GazeFrom(cursor, bounds, dog == 0 ? 91 : 89, 80);
    }

    private static int GazeFrom(Point cursor, Rectangle bounds, double eyeX, double eyeY)
    {
        double x = cursor.X - (bounds.Left + bounds.Width*eyeX/256);
        double y = cursor.Y - (bounds.Top + bounds.Height*eyeY/256);
        double radius = Math.Max(bounds.Width*.55,Math.Sqrt(x*x+y*y));
        int column = 4 + (int)Math.Round(4*x/radius);
        int row = 4 + (int)Math.Round(4*y/radius);
        return row*9+column;
    }

    private void PaintFrame()
    {
        var a = activity.Current;
        count = a.Count;
        int nextState = a.Attention ? 4 : count == 0 ? 0 : count == 1 ? 2 : 3;
        long now = clock.ElapsedMilliseconds;
        if (dragMoving) AdvanceDrag(now);
        int wasState = state;
        long wasGesture = gestureStarted;
        int desired = SelectFrame(nextState, now, HoverRequested(nextState, now));
        bool arrived;
        bool restarted = interactionDog < 0 && (wasState != state || wasGesture != gestureStarted);
        int nextFrame = transitions.Advance(frame, desired, restarted, now, out arrived);
        if (arrived)
        {
            // Start the requested clip on its matching first frame.
            if (interactionDog >= 0) interactionStarted = now;
            else if (gestureStarted >= 0) gestureStarted = now;
            else if (state != 0) stateStarted = now;
        }
        timer.Interval = transitions.Active || dragMoving ? PoseTransitions.TimerMs : FrameMs;
        frame = nextFrame;
        int display = nextFrame;
        if (bottomDocked)
        {
            // The cropped face sits lower in the tile than either full-body gaze bank.
            display = PeekDog*FramesPerDog + GazeFrom(Cursor.Position, PetBounds, PeekHeadX, 206);
        }
        else if (state == 0 && interactionDog < 0 && gestureStarted < 0 && !transitions.Active)
        {
            int idleDog = nextFrame/FramesPerDog;
            display = (PoseTransitions.BankCount+idleDog)*FramesPerDog + GazePose(Cursor.Position,PetBounds,idleDog);
        }
        float angle = bottomDocked ? 0 : (float)Math.Round(dragAngle, 2);
        float stretch = bottomDocked ? 0 : (float)Math.Round(dragStretch, 3);
        var window = WindowPlacement;
        if (display == paintedFrame && paintedAngle == angle && paintedStretch == stretch &&
            paintedGrip == dragGrip && surface != null && surface.Side == window.Width)
        {
            if (window != presentedPlacement)
            {
                surface.Present(Handle,window.Location);
                presentedPlacement = window;
            }
            return;
        }
        int dog = display/FramesPerDog;
        if (currentAtlas == null || currentAtlas.Dog != dog)
        {
            if (previousAtlas != null && previousAtlas.Dog == dog)
            { var keep = currentAtlas; currentAtlas = previousAtlas; previousAtlas = keep; }
            else
            {
                if (previousAtlas != null) previousAtlas.Dispose();
                previousAtlas = currentAtlas; currentAtlas = new DogAtlas(skin, dog);
            }
        }
        if (surface == null || surface.Side != window.Width)
        {
            if (surface != null) surface.Dispose();
            surface = new PetSurface(window.Width);
        }
        var pet = new Rectangle(petOffset,PetBounds.Size);
        var grip = new PointF(pet.Left+pet.Width*dragGrip.X, pet.Top+pet.Height*dragGrip.Y);
        surface.Paint(Handle, window.Location, currentAtlas.Pixels, display%FramesPerDog, pet, grip, angle, stretch);
        presentedPlacement = window;
        paintedFrame = display;
        paintedAngle = angle;
        paintedStretch = stretch;
        paintedGrip = dragGrip;
    }

    private void OpenCodex() { CodexDesktop.Activate(); activity.AcknowledgeFailures(); }
    private bool UpdateDragTarget(Point cursor, long now)
    {
        var threshold = SystemInformation.DragSize;
        if (!dragged && Math.Abs(cursor.X-pressCursor.X) < Math.Max(2,threshold.Width/2) &&
                        Math.Abs(cursor.Y-pressCursor.Y) < Math.Max(2,threshold.Height/2)) return false;
        bool firstMove = !dragged;
        if (firstMove)
        {
            var pet = PetBounds;
            pressGrip = new PointF((pressCursor.X-pet.Left)/(float)pet.Width,
                                   (pressCursor.Y-pet.Top)/(float)pet.Height);
            pickupStarted = now;
            pickupDuration = Math.Max(160, transitions.TravelMilliseconds(frame,DragDog));
            dragX = pet.Left; dragY = pet.Top;
            speedX = speedY = angularSpeed = 0;
            stretchSpeed = 5.5;
            lastDragStep = now;
            dragMoving = dragged = true;
        }
        var screen = Screen.FromPoint(cursor);
        dragWorkArea = screen.WorkingArea;
        var size = FittedSize(screen, dragWorkArea);
        dragCursor = cursor;
        dragGoal.Size = size;
        int snap = Math.Max(6, size.Width/9);
        bottomDocked = cursor.Y >= dragWorkArea.Bottom - (bottomDocked ? 2*snap : snap);
        return firstMove;
    }

    // Exact underdamped spring step for the elapsed time between Windows repaints.
    private static void Spring(ref double value, ref double speed, double goal, double frequency, double damping, double seconds)
    {
        double decay = frequency*damping;
        double oscillation = frequency*Math.Sqrt(1-damping*damping);
        double phase = oscillation*seconds;
        double cosine = Math.Cos(phase), sine = Math.Sin(phase)/oscillation;
        double falloff = Math.Exp(-decay*seconds), offset = value-goal;
        value = goal + falloff*(offset*cosine+(speed+decay*offset)*sine);
        speed = falloff*(speed*cosine-(decay*speed+frequency*frequency*offset)*sine);
    }

    private void AdvanceDrag(long now)
    {
        double seconds = Math.Max(0,now-lastDragStep)/1000.0;
        lastDragStep = now;
        int side = dragGoal.Width;
        if (dragged)
        {
            // Ease from the point under the pointer to the crown while the
            // animation advances from the current pose to the hanging pose.
            float t = Math.Max(0, Math.Min(1, (now-pickupStarted)/(float)pickupDuration));
            float ease = t*t*(3-2*t);
            dragGrip = new PointF(pressGrip.X+(HeadGrip.X-pressGrip.X)*ease,
                                  pressGrip.Y+(HeadGrip.Y-pressGrip.Y)*ease);
            var point = new PointF(dragCursor.X-side*dragGrip.X, dragCursor.Y-side*dragGrip.Y);
            if (bottomDocked)
            {
                point = KeepInWorkArea(new PointF(dragCursor.X-side*PeekHeadX/256f, dragWorkArea.Bottom-side),
                                       dragGoal.Size, dragWorkArea);
            }
            dragGoal.Location = Point.Round(point);
        }
        if (bottomDocked) { dragY = dragGoal.Top; speedY = 0; }
        double dx = dragGoal.Left-dragX, dy = dragGoal.Top-dragY;
        double distance = Math.Sqrt(dx*dx+dy*dy);
        double maxLag = side*.38;
        if (distance > maxLag)
        {
            dx *= maxLag/distance; dy *= maxLag/distance;
            dragX = dragGoal.Left-dx; dragY = dragGoal.Top-dy;
        }
        Spring(ref dragX,ref speedX,dragGoal.Left,31,.55,seconds);
        Spring(ref dragY,ref speedY,dragGoal.Top,31,.55,seconds);

        double tilt = dragged && !bottomDocked ? dx/side*54 : 0;
        double stretch = dragged && !bottomDocked ? -dy/side*.40 : 0;
        Spring(ref dragAngle,ref angularSpeed,tilt,25,.45,seconds);
        Spring(ref dragStretch,ref stretchSpeed,stretch,28,.40,seconds);
        dragAngle = Math.Max(-28,Math.Min(28,dragAngle));
        dragStretch = Math.Max(-.20,Math.Min(.24,dragStretch));

        if (!dragged && Math.Abs(dragGoal.Left-dragX)+Math.Abs(dragGoal.Top-dragY) < .5 &&
            Math.Abs(speedX)+Math.Abs(speedY) < side*.08 && Math.Abs(dragAngle) < .2 &&
            Math.Abs(angularSpeed) < 6 && Math.Abs(dragStretch) < .003 && Math.Abs(stretchSpeed) < .08)
        {
            SetDragBounds(dragGoal,0);
            FinishDragMotion();
            return;
        }
        // The held head follows the cursor. The trailing spring drives the
        // swing while held, then brings the pose to rest on release.
        var visible = dragged ? dragGoal : new Rectangle((int)Math.Round(dragX),(int)Math.Round(dragY),side,side);
        SetDragBounds(visible,(int)Math.Ceiling(side*.42));
    }

    private void FinishDragMotion()
    {
        if (!dragMoving) return;
        dragMoving = false;
        var pet = PetBounds;
        pet.Location = Point.Round(KeepInWorkArea(pet.Location,pet.Size,dragWorkArea));
        SetDragBounds(pet,0);
        dragAngle = dragStretch = angularSpeed = stretchSpeed = 0;
        SavePreferences();
    }
    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case 0x0021: m.Result = new IntPtr(3); return; // MA_NOACTIVATE
            case 0x0201: case 0x0203: // left down / double click
                FinishDragMotion();
                pressCursor = Cursor.Position;
                lastHitPoint = pressCursor;
                dragged = false; pressed = true; Capture = true; return;
            case 0x0200:
                if (pressed)
                {
                    if (UpdateDragTarget(Cursor.Position, clock.ElapsedMilliseconds)) PaintFrame();
                    return;
                }
                break;
            case 0x0202:
                if (pressed)
                {
                    long now = clock.ElapsedMilliseconds;
                    UpdateDragTarget(Cursor.Position, now);
                    bool moved = dragged;
                    if (moved)
                    {
                        AdvanceDrag(now);
                        var pet = PetBounds;
                        dragX = pet.Left; dragY = pet.Top;
                        dragGoal.Location = Point.Round(KeepInWorkArea(dragGoal.Location,dragGoal.Size,dragWorkArea));
                        speedX *= .22; speedY *= .22;
                        stretchSpeed = Math.Min(0,stretchSpeed)-6.5;
                    }
                    pressed = dragged = false; Capture = false;
                    if (!moved) clickRequested = true;
                    PaintFrame();
                    if (!moved) OpenCodex();
                }
                return;
            case 0x0215: // capture cancelled
                if (pressed && dragged) FinishDragMotion();
                pressed = dragged = false; break;
            case 0x007e: case 0x02e0: case 0x001a: // display, DPI, work area
                if (IsHandleCreated && !Disposing && !IsDisposed)
                    BeginInvoke((Action)delegate {
                        if (!IsDisposed && !pressed && !dragMoving)
                        {
                            var pet = PetBounds;
                            Place(pet.Location,Screen.FromRectangle(pet));
                        }
                    });
                break;
            case 0x8002: m.Result = new IntPtr(count); return;
            case 0x8003: m.Result = new IntPtr(frame); return;
        }
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            FinishDragMotion();
            timer.Dispose();
            if (activity != null) activity.Dispose();
            if (surface != null) surface.Dispose();
            ClearAtlases();
            menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
