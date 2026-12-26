using System;
using System.Diagnostics;
using System.Drawing;
using System.Collections.Generic;
using System.Threading;
using DXVision;
using HarmonyLib;

namespace TABMP;

// Test-only platform for the GOG replay harness. Keep initialization and map loading
// on the game thread. There is no graphics device, texture upload, display or input.
internal sealed class NullPlatform : DXPlatform, IDXRenderer, IDXNativeCursorManager
{
    static NullPlatform instance;
    static readonly Size size = new Size(800, 600);
    readonly SilentSound sound = new SilentSound();
    int loadRequests, drawRequests, bitmaps;

    public static void Install()
    {
        var h = new Harmony("tabmp.diagnostics.platform");
        foreach (string name in new[] { "Run", "Init" })
            h.Patch(AccessTools.Method(typeof(DXGame), name, new[] { typeof(DXPlatform), typeof(DXScreenParameters) }),
                prefix: new HarmonyMethod(typeof(NullPlatform), nameof(Substitute)));
        Log.Info("HEADLESS platform ready");
    }

    public static void Report()
    {
        if (instance == null || !ReferenceEquals(DXPlatform.Current, instance))
            throw new InvalidOperationException("Expected the offline platform");
        Log.Info($"HEADLESS images={instance.loadRequests} drawRequests={instance.drawRequests} bitmaps={instance.bitmaps}");
    }

    static void Substitute(ref DXPlatform __0)
    {
        __0 = instance ?? (instance = new NullPlatform());
        Log.Info("HEADLESS platform selected");
    }

    public override void Init(DXScreenParameters parameters) { Log.Info("HEADLESS init"); }
    public override void Run(DXScreenParameters parameters)
    {
        Log.Info("HEADLESS entering load");
        var game = DXGame.Current;
        var show = AccessTools.Method(typeof(DXGame), "Show", Type.EmptyTypes);
        var update = (Action)Delegate.CreateDelegate(typeof(Action), game, AccessTools.Method(typeof(DXGame),"OnRender", Type.EmptyTypes));
        var sw = Stopwatch.StartNew();
        try
        {
            show.Invoke(game, null);
            Log.Info("HEADLESS game shown");
            int frames = 0;
            long timeout = ReplayClock.TestSeat ? 660 + Config.Current.MaxTicks / 10 : 150;
            while (sw.Elapsed.TotalSeconds < timeout)
            {
                update();
                if (++frames % 500 == 0)
                    Log.Info($"HEADLESS startup cycles={frames} images={loadRequests} objects={drawRequests}");
                Thread.Sleep(10);
            }
            throw new TimeoutException($"Simulation did not finish within {timeout}s");
        }
        catch(Exception ex)
        {
            Log.Error("HEADLESS startup failed", ex);
            Environment.Exit(4);
        }
    }

    public override IntPtr WindowHandle => IntPtr.Zero;
    public override string Name => "TABMP offline probe";
    public override void OnScreenParametersChanged() { }
    public override void ReadInputState(DXInputState state) { }
    public override void Dispose() { }
    public override void ResetInput() { }
    public override bool SupportsRenderingAsChildControl => false;
    public override bool SupportsRenderingAsWindow => true;
    public override IDXRenderer GetRenderer() => this;
    public override DXSoundPlayer GetSoundPlayer() => sound;
    public override IDXNativeCursorManager GetCursorManager() => this;
    public override IDXVideo GetVideoInterface() => null;
    public override IDXClipboardManager GetClipboardManager() => null;
    public override int GetNMonitorsAvailable() => 1;
    public override string GetMonitorName(int n) => Name;
    public override string GetMonitorsInfo() => Name;
    public override Size GetMonitorResolution(int n) => size;
    public override DXScreenParameters_FullScreen GetCurrentScreenParameters(int n) => new DXScreenParameters_FullScreen(size, 60, 0, null);
    public override Rectangle GetWindowClientArea() => new Rectangle(Point.Empty, size);
    public override char? InputChar { get; set; }
    public override void ConsoleWriteLine(string text, object[] parameters) { }
    public override void MessageBoxShowOK(TMessageBox type, string title, string text) {Log.Warn("HEADLESS dialog " + title + " " + text);}
    public override bool MessageBoxShowYesNo(string title, string text) => false;
    public override bool? MessageBoxShowYesNoCancel(string title, string text) => null;
    public override bool MessageBoxAskForTextOKCancel(string title, string text, ref string editText) => false;
    public override void MessageBoxStartTask(string title, string text) { }
    public override void MessageBoxFinishTask() { }
    public override void SetMousePosition(Point value) { }

    public bool SupportNativeCursors => false;
    public bool Visible { get; set; }
    public void SetNativeCursor(object nativeCursor) { }
    public object GetDefaultNativeCursor(DXDefaultCursors type) => null;
    public object LoadNativeCursorFromFile(string file, SizeF? hotSpot) => null;
    public object CreateNativeCursorFromBitmap(Bitmap bmp, Size s, Point p) => null;
    public object CreateNativeInvisibleCursor() => null;

    public Size MaxTextureSize => new Size(4096, 4096);
    public long AvailableTextureMemory => 0;
    public bool Enabled => true;
    public void InitRenderer(object control) { }
    public void FinishRenderer() { }
    public void StartScene(DXScene scene, Color backColor, DXImageNativeTexture target) { }
    public void FinishScene() { }
    public void ScreenParametersChanged() { }
    public void DrawObject(DXObject obj) { drawRequests++; }
    public void SetScissorRect(Rectangle? rect) { }
    public void UnloadImage(object texture) { }
    public object LoadImage(DXImage image) { loadRequests++; return new object(); }

    // The minimap loader retries indefinitely if it gets null. It needs the
    // image dimensions but the offline clock never displays its pixels.
    Bitmap EmptyImage(Size dimensions)
    {
        if (dimensions.Width < 1 || dimensions.Height < 1 || dimensions.Width > 4096 || dimensions.Height > 4096)
            throw new InvalidOperationException("Unexpected image size " + dimensions);
        if (++bitmaps <= 5) Log.Info("HEADLESS bitmap request " + dimensions);
        return new Bitmap(dimensions.Width, dimensions.Height);
    }

    public Bitmap CaptureScreen(Size? s) => EmptyImage(s ?? size);
    public Bitmap BitmapFromTexture(DXImage image) => EmptyImage(image.Size);
    public List<DXDisplayMode> GetDisplayModes(int n) => new List<DXDisplayMode> { GetScreenDisplayMode(n) };
    public DXDisplayMode GetScreenDisplayMode(int n) => new DXDisplayMode(size, 60);
    public string GetGPUsInfo() => "none";
    public void Reset() { }
    public Size SelectResolution(Size s) => size;

    sealed class SilentSound : DXSoundPlayer
    {
        public override void Init() { }
        public override void Finish() { }
        public override void Clear() { }
        public override void PlaySound(object h) { }
        public override bool IsSoundLoopped(object h) => false;
        public override void StopSound(object h) { }
        public override void SetSoundVolume(object h, float v) { }
        public override void SetSoundPan(object h, float v) { }
        public override float GetSoundVolume(object h) => 0;
        public override bool IsSoundStopped(object h) => true;
        public override bool IsSoundPaused(object h) => false;
        public override void SetSoundPaused(object h, bool pause) { }
        public override void SetSoundPosition(object h, PointF pos, float height) { }
        public override int LoadSound(string file, bool loop, bool is3D) => 0;
        public override void UnLoadSound(object h) { }
        public override void SetActorPosition(PointF pos, float height) { }
        public override void SetSoundDistances(object h, float min, float max) { }
        public override void SetSoundSpeed(object h, float speed) { }
        public override float GetSoundSpeed(object h) => 1;
        public override void PauseAll(bool pause) { }
        public override void SetSoundTime(object h, double second) { }
        public override void Update() { }
    }
}
