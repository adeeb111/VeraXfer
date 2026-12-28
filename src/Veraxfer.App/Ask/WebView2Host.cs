// Ask: the smallest WebView2 host VeraXfer needs, with no SDK files shipped (from AdeeboMeter's Ask pilot, 12-13 Dec 2026).
// It loads EmbeddedBrowserWebView.dll from the WebView2 Runtime already on the PC (Windows 10 and 11 have it) and calls the
// runtime's COM interfaces through their vtables, the way the open WebView2 loaders do (webview/webview, go-webview2).
// Only the calls Ask uses are declared; slot numbers are WebView2.h's order.
// The page is served from one folder through a virtual host name; every other request is refused and counted, so
// "no network calls" is measured, not assumed. New windows and leaving the page are refused; no dialogs, DevTools,
// context menu or host objects: the page reaches VeraXfer only by messages.
#nullable disable
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Veraxfer.App.Ask;

sealed class WebView2Host : IDisposable
{
    public const string Host = "veraxferask.example";   /* .example never resolves: nothing can reach a real server by this name */
    public static string Origin { get { return "https://" + Host + "/"; } }

    // ---------- the runtime
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern IntPtr GetProcAddress(IntPtr mod, [MarshalAs(UnmanagedType.LPStr)] string name);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateEnvFn([MarshalAs(UnmanagedType.U1)] bool checkRunning, int runtimeType, [MarshalAs(UnmanagedType.LPWStr)] string userData, IntPtr options, IntPtr handler);

    // the installed runtime's folder (EdgeUpdate's EBWebView value), machine-wide first, then this user's
    public static string RuntimeDir(out string version)
    {
        version = "";
        const string key = @"SOFTWARE\Microsoft\EdgeUpdate\ClientState\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry32))
                using (var k = b.OpenSubKey(key))
                {
                    var v = k == null ? null : k.GetValue("EBWebView") as string;
                    if (string.IsNullOrEmpty(v)) continue;
                    version = System.IO.Path.GetFileName(v.TrimEnd('\\', '/'));
                    return v;
                }
            }
            catch (Exception e) { if (e is OutOfMemoryException) throw; }
        }
        return null;
    }
    internal static string ClientDll(string dir)
    {
        string arch = Environment.Is64BitProcess ? "x64" : "x86";
        return System.IO.Path.Combine(System.IO.Path.Combine(System.IO.Path.Combine(dir, "EBWebView"), arch), "EmbeddedBrowserWebView.dll");
    }

    // ---------- vtable calls
    internal static T Slot<T>(IntPtr obj, int slot) where T : class
    {
        IntPtr vt = Marshal.ReadIntPtr(obj);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vt, slot * IntPtr.Size), typeof(T));
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int QiFn(IntPtr self, ref Guid iid, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate uint RefFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int OutPtrFn(IntPtr self, out IntPtr v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int OutUIntFn(IntPtr self, out uint v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int StrFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string s);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int IntFn(IntPtr self, int v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int VoidFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int PtrFn(IntPtr self, IntPtr v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int RectFn(IntPtr self, RECT r);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int AddFn(IntPtr self, IntPtr handler, out long token);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int FilterFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string uri, int context);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int HwndFn(IntPtr self, IntPtr hwnd, IntPtr handler);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int MapFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string host, [MarshalAs(UnmanagedType.LPWStr)] string folder, int access);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int RespFn(IntPtr self, IntPtr content, int status, [MarshalAs(UnmanagedType.LPWStr)] string reason, [MarshalAs(UnmanagedType.LPWStr)] string headers, out IntPtr response);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    internal static void Release(ref IntPtr p) { if (p != IntPtr.Zero) { Slot<RefFn>(p, 2)(p); p = IntPtr.Zero; } }
    internal static void AddRef(IntPtr p) { if (p != IntPtr.Zero) Slot<RefFn>(p, 1)(p); }
    internal static string TakeString(IntPtr s) { if (s == IntPtr.Zero) return null; try { return Marshal.PtrToStringUni(s); } finally { Marshal.FreeCoTaskMem(s); } }

    // a COM object of our own with one Invoke: the runtime holds it while it may call it, we free it when the host closes
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int QiRawFn(IntPtr self, IntPtr iid, IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int InvokeFn(IntPtr self, IntPtr a, IntPtr b);
    internal sealed class Handler
    {
        public IntPtr Ptr; IntPtr vtable; readonly QiRawFn qi; readonly RefFn addRef, release; readonly InvokeFn invoke;
        public Handler(Action<IntPtr, IntPtr> on)
        {
            qi = (self, iid, obj) => { if (obj != IntPtr.Zero) Marshal.WriteIntPtr(obj, self); return 0; };
            addRef = self => 1; release = self => 1;
            invoke = (self, a, b) => { try { on(a, b); } catch (Exception e) { if (e is OutOfMemoryException) throw; AskLog.Write("webview: " + e.Message); } return 0; };
            vtable = Marshal.AllocHGlobal(IntPtr.Size * 4);
            Marshal.WriteIntPtr(vtable, 0, Marshal.GetFunctionPointerForDelegate(qi));
            Marshal.WriteIntPtr(vtable, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(addRef));
            Marshal.WriteIntPtr(vtable, IntPtr.Size * 2, Marshal.GetFunctionPointerForDelegate(release));
            Marshal.WriteIntPtr(vtable, IntPtr.Size * 3, Marshal.GetFunctionPointerForDelegate(invoke));
            Ptr = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(Ptr, vtable);
        }
        public void Free() { if (Ptr != IntPtr.Zero) { Marshal.FreeHGlobal(Ptr); Marshal.FreeHGlobal(vtable); Ptr = vtable = IntPtr.Zero; } }
    }

    // ---------- one browser view in one window
    IntPtr env, ctl, wv; readonly List<Handler> handlers = new List<Handler>(); readonly List<KeyValuePair<int, long>> tokens = new List<KeyValuePair<int, long>>();
    readonly IntPtr hwnd; readonly string folder; readonly string startPage;
    public Action<string> Message; public Action<string> Failed;
    public int Blocked; public readonly List<string> BlockedHosts = new List<string>();
    public uint BrowserPid;
    public bool Closed { get; private set; }

    public WebView2Host(IntPtr hwnd, string folder, string startPage) { this.hwnd = hwnd; this.folder = folder; this.startPage = startPage; }
    Handler H(Action<IntPtr, IntPtr> on) { var h = new Handler(on); handlers.Add(h); return h; }

    // one small page needs one browser process: no separate renderer, GPU, network or storage process, software drawing,
    // and a small JS engine (12 Dec bench, peak while answering: 196 MB in 6 processes -> about 85 MB in 2)
    // (V8's lite mode would save some more, but it turns WebAssembly off, and the reading model is that)
    public const string Args = "--single-process --in-process-gpu --disable-gpu --disable-gpu-compositing --disable-software-rasterizer --renderer-process-limit=1 --enable-features=NetworkServiceInProcess2 --disable-features=msSmartScreenProtection,SpareRendererForSitePerProcess,BackForwardCache,StorageServiceOutOfProcess \"--js-flags=--optimize-for-size --max-semi-space-size=1\"";
    /* the most memory Ask's browser may take, kept by Windows: past it Ask stops, never the PC. Measured 27 Dec with the
       reading model in use: 197 MB at most. */
    public const int LimitMb = 300;
    int Limit { get { return int.TryParse(Environment.GetEnvironmentVariable("VX_ASK_LIMIT_MB"), out var mb) && mb is >= 50 and < LimitMb ? mb : LimitMb; } }   /* the variable only lowers it, for tests */
    Veraxfer.Engine.MemoryLimit held;
    void Hold()
    {
        if (BrowserPid == 0) { Fail("Ask couldn't be given its memory limit, so it didn't start."); return; }
        try { held = Veraxfer.Engine.MemoryLimit.On((int)BrowserPid, Limit * 1048576L); AskLog.Write("ask open: at most " + Limit + " MB"); }
        catch (System.ComponentModel.Win32Exception e) { Fail("Ask couldn't be given its memory limit, so it didn't start (" + e.Message + ")."); }
    }
    /* why the browser ended: at its limit, or something else */
    string Ended()
    {
        long peak = held == null ? 0 : held.Peak / 1048576; AskLog.Write("ask webview: its process ended, " + peak + " MB at most of " + Limit);
        return (peak >= Limit * 3 / 4 ? "Ask reached its memory limit (" + Limit + " MB) and stopped." : "Ask stopped.") + "\nYour transfers go on. Click here to start Ask again.";
    }
    public Action<string> Stopped;
    // starts the runtime on this thread; Failed is called if it can't (the page itself says when it is ready)
    readonly System.Diagnostics.Stopwatch since = System.Diagnostics.Stopwatch.StartNew();
    void Took(string what, System.Diagnostics.Stopwatch sw) { AskLog.Write("ask open: " + what + " " + sw.ElapsedMilliseconds + " ms (at " + since.ElapsedMilliseconds + " ms)"); }   /* where the window thread spends its time while opening */
    /* a browser is starting on this thread: its arguments are read from one variable of the whole process, so one at a time */
    internal static bool Starting;
    public void Start(string userData)
    {
        if (Closed) return;
        if (Starting)
        {
            var wait = new System.Windows.Forms.Timer { Interval = 100 };
            wait.Tick += (_, _) => { wait.Dispose(); Start(userData); };
            wait.Start(); return;
        }
        var sw0 = System.Diagnostics.Stopwatch.StartNew();
        string ver, dir = RuntimeDir(out ver);
        if (dir == null) { Fail("The WebView2 Runtime isn't installed (it comes with Windows 10 and 11, and with Edge)."); return; }
        string dll = ClientDll(dir);
        IntPtr mod = LoadLibraryW(dll); Took("runtime folder + LoadLibrary", sw0);
        if (mod == IntPtr.Zero) { Fail("Couldn't load the WebView2 Runtime " + ver + " (error " + Marshal.GetLastWin32Error() + ")."); return; }
        IntPtr f = GetProcAddress(mod, "CreateWebViewEnvironmentWithOptionsInternal");
        if (f == IntPtr.Zero) { Fail("This WebView2 Runtime (" + ver + ") is one Ask can't start."); return; }
        var create = (CreateEnvFn)Marshal.GetDelegateForFunctionPointer(f, typeof(CreateEnvFn));
        /* fewer, smaller browser processes: the runtime reads its extra arguments from this variable when it starts the
           browser; set only until the environment exists, then the old value is back (VX_ASK_ARGS overrides, for the bench) */
        const string ArgsVar = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
        string oldArgs = Environment.GetEnvironmentVariable(ArgsVar), args = Environment.GetEnvironmentVariable("VX_ASK_ARGS") ?? Args;
        Environment.SetEnvironmentVariable(ArgsVar, args); AskLog.Write("ask open: browser arguments " + args);
        Starting = true;
        Action restore = () => { Environment.SetEnvironmentVariable(ArgsVar, oldArgs); Starting = false; };
        var onEnv = H((hr, e) => { restore(); if ((int)(long)hr < 0 || e == IntPtr.Zero) { Fail("WebView2 didn't start (0x" + ((int)(long)hr).ToString("X8") + ")."); return; } AddRef(e); env = e; MakeController(); });
        var sw1 = System.Diagnostics.Stopwatch.StartNew(); int r = create(true, 0, userData, IntPtr.Zero, onEnv.Ptr); Took("create environment (call)", sw1);
        if (r < 0) { restore(); Fail("WebView2 didn't start (0x" + r.ToString("X8") + ")."); }
    }
    void Fail(string why) { AskLog.Write("ask webview: " + why); var f = Failed; if (f != null) f(why); }

    // MemoryUsageTargetLevel = Low; with again, back to Normal first, so the runtime purges its caches once more
    string SetLow(bool again)
    {
        if (wv == IntPtr.Zero || Closed) return "no view";
        var iid19 = new Guid("6921F954-79B0-437F-A997-C85811897C68"); IntPtr wv19;
        if (Slot<QiFn>(wv, 0)(wv, ref iid19, out wv19) < 0 || wv19 == IntPtr.Zero) return "- this runtime has no ICoreWebView2_19";
        try
        {
            uint lv0 = 99, lv1 = 99;
            if (Slot<OutUIntFn>(wv19, 119)(wv19, out lv0) < 0 || lv0 > 1) return "not set (" + lv0 + ")";   /* read first: a wrong slot count changes nothing */
            if (again && lv0 == 1) Slot<IntFn>(wv19, 120)(wv19, 0);
            bool ok = Slot<IntFn>(wv19, 120)(wv19, 1) >= 0 && Slot<OutUIntFn>(wv19, 119)(wv19, out lv1) >= 0 && lv1 == 1;
            return ok ? "on" : "not set (" + lv0 + "/" + lv1 + ")";
        }
        finally { Release(ref wv19); }
    }
    // after an answer, once Ask is quiet: the browser drops the caches the answer filled
    public void Trim() { var sw = System.Diagnostics.Stopwatch.StartNew(); string r = SetLow(true); AskLog.Write("ask: trimmed (" + r + ") in " + sw.ElapsedMilliseconds + " ms; at most " + (held == null ? 0 : held.Peak / 1048576) + " MB so far"); }

    void MakeController()
    {
        if (Closed) return;
        var onCtl = H((hr, c) =>
        {
            if ((int)(long)hr < 0 || c == IntPtr.Zero) { Fail("WebView2 couldn't make its view (0x" + ((int)(long)hr).ToString("X8") + ")."); return; }
            if (Closed) return;
            AddRef(c); ctl = c; var sw2 = System.Diagnostics.Stopwatch.StartNew();
            IntPtr w; Slot<OutPtrFn>(ctl, 25)(ctl, out w); wv = w;   /* ICoreWebView2Controller::get_CoreWebView2 */
            Setup(); Took("view made, set up and navigating", sw2);
        });
        int r = Slot<HwndFn>(env, 3)(env, hwnd, onCtl.Ptr);   /* ICoreWebView2Environment::CreateCoreWebView2Controller */
        if (r < 0) Fail("WebView2 couldn't make its view (0x" + r.ToString("X8") + ").");
    }

    void Setup()
    {
        IntPtr s; Slot<OutPtrFn>(wv, 3)(wv, out s);   /* get_Settings */
        if (s != IntPtr.Zero)
        {
            Slot<IntFn>(s, 6)(s, 1);    /* web messages on: the bridge */
            Slot<IntFn>(s, 8)(s, 0);    /* no alert/confirm/prompt dialogs: no pop-ups */
            Slot<IntFn>(s, 10)(s, 0);   /* no status bar */
            Slot<IntFn>(s, 12)(s, 0);   /* no DevTools */
            Slot<IntFn>(s, 14)(s, 0);   /* no browser right-click menu */
            Slot<IntFn>(s, 16)(s, 0);   /* no host objects: the page reaches C# only by messages */
            Slot<IntFn>(s, 18)(s, 0);   /* no Ctrl+wheel zoom */
            Release(ref s);
        }
        uint pid; if (Slot<OutUIntFn>(wv, 37)(wv, out pid) >= 0) BrowserPid = pid;
        Hold(); if (held == null) return;
        // the folder, served under the virtual host (ICoreWebView2_3::SetVirtualHostNameToFolderMapping, access: deny CORS)
        var iid3 = new Guid("A0D6DF20-3B92-416D-AA0C-437A9C727857"); IntPtr wv3;
        if (Slot<QiFn>(wv, 0)(wv, ref iid3, out wv3) < 0 || wv3 == IntPtr.Zero) { Fail("This WebView2 Runtime is too old for Ask (needs 1.0.864 or newer)."); return; }
        int mr = Slot<MapFn>(wv3, 71)(wv3, Host, folder, 2);
        Release(ref wv3);
        if (mr < 0) { Fail("Couldn't serve the Ask page (0x" + mr.ToString("X8") + ")."); return; }
        // ICoreWebView2_19 MemoryUsageTargetLevel = Low (1): the runtime keeps less in memory. Slots counted along
        // ICoreWebView2_2.._19 (get 119, put 120); read first and read back, so a wrong count changes nothing
        string lv = SetLow(false); AskLog.Write("ask open: memory target low " + lv);
        // every request is seen; any that isn't this folder is refused and counted
        Slot<FilterFn>(wv, 57)(wv, "*", 0);   /* AddWebResourceRequestedFilter, all kinds */
        Add(55, H((sender, args) => OnRequest(args)));
        Add(34, H((sender, args) =>   /* add_WebMessageReceived */
        {
            IntPtr p; if (Slot<OutPtrFn>(args, 5)(args, out p) < 0) return;   /* TryGetWebMessageAsString */
            string m = TakeString(p); var h = Message; if (m != null && h != null) h(m);
        }));
        Add(25, H((sender, args) => { if (Closed) return; var f = Stopped; string why = Ended(); if (f != null) f(why); }));   /* add_ProcessFailed */
        // permissions: every one is refused (microphone, camera, location, notifications, clipboard...)
        Add(23, H((sender, args) =>   /* add_PermissionRequested */
        {
            uint kind; if (Slot<OutUIntFn>(args, 4)(args, out kind) < 0) kind = 0;   /* get_PermissionKind */
            Slot<IntFn>(args, 7)(args, 2);   /* put_State: deny */
            AskLog.Write("ask: refused a permission (" + kind + ")");
        }));
        // security hunt 13 Dec: no window of its own (window.open, a target=_blank link) and no page but this folder - a new
        // window would have been the runtime's, outside the request filter
        Add(44, H((sender, args) => { Slot<IntFn>(args, 6)(args, 1); Blocked++; AskLog.Write("ask: refused a new window"); }));   /* add_NewWindowRequested: put_Handled(TRUE) with no window = none opens */
        Add(7, H((sender, args) =>   /* add_NavigationStarting */
        {
            IntPtr pu; string uri = null; if (Slot<OutPtrFn>(args, 3)(args, out pu) >= 0) uri = TakeString(pu);   /* get_Uri */
            if (uri != null && (uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase) || uri == "about:blank")) return;
            Slot<IntFn>(args, 8)(args, 1); Blocked++; AskLog.Write("ask: refused to leave the page");   /* put_Cancel(TRUE) */
        }));
        Resize(); Slot<IntFn>(ctl, 4)(ctl, 1);   /* put_IsVisible */
        Slot<StrFn>(wv, 5)(wv, Origin + startPage);   /* Navigate */
    }
    void Add(int slot, Handler h) { long t; if (Slot<AddFn>(wv, slot)(wv, h.Ptr, out t) >= 0) tokens.Add(new KeyValuePair<int, long>(slot + 1, t)); }

    void OnRequest(IntPtr args)
    {
        IntPtr req; if (Slot<OutPtrFn>(args, 3)(args, out req) < 0 || req == IntPtr.Zero) return;   /* get_Request */
        IntPtr pu; string uri = null; if (Slot<OutPtrFn>(req, 3)(req, out pu) >= 0) uri = TakeString(pu);   /* get_Uri */
        Release(ref req);
        if (uri != null && uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) return;   /* the page's own folder */
        Blocked++;
        string host = "?"; Uri u; if (uri != null && Uri.TryCreate(uri, UriKind.Absolute, out u)) host = u.Scheme + "://" + u.Host;
        lock (BlockedHosts) if (BlockedHosts.Count < 20 && !BlockedHosts.Contains(host)) BlockedHosts.Add(host);
        AskLog.Write("ask: refused a request to " + host);
        IntPtr resp; if (Slot<RespFn>(env, 4)(env, IntPtr.Zero, 403, "Blocked by VeraXfer", "", out resp) >= 0 && resp != IntPtr.Zero)   /* CreateWebResourceResponse */
        {
            Slot<PtrFn>(args, 5)(args, resp);   /* put_Response */
            Release(ref resp);
        }
    }

    public int BottomInset;   /* pixels at the bottom the page leaves to the window (AskWindow's approval strip) */
    public void Resize()
    {
        if (ctl == IntPtr.Zero || Closed) return;
        RECT r; GetClientRect(hwnd, out r);
        r.Bottom = Math.Max(r.Top, r.Bottom - BottomInset);   /* room for the window's own approval strip */
        Slot<RectFn>(ctl, 6)(ctl, r);   /* put_Bounds */
    }
    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetClientRect(IntPtr h, out RECT r);

    // to the page, as a string it JSON.parses
    public bool Post(string json) { if (wv == IntPtr.Zero || Closed) return false; return Slot<StrFn>(wv, 33)(wv, json) >= 0; }   /* PostWebMessageAsString */

    // closes the view and lets go of the runtime: the browser processes end once nothing holds them
    public void Dispose()
    {
        if (Closed) return; Closed = true;
        try
        {
            if (wv != IntPtr.Zero) foreach (var t in tokens) { long tk = t.Value; Slot<AddRemove>(wv, t.Key)(wv, tk); }
            if (ctl != IntPtr.Zero) Slot<VoidFn>(ctl, 24)(ctl);   /* Close */
        }
        catch (Exception e) { if (e is OutOfMemoryException) throw; AskLog.Write("ask webview close: " + e.Message); }
        Release(ref wv); Release(ref ctl); Release(ref env);
        if (held != null) { held.Dispose(); held = null; }   /* the limit stays on the browser until it is gone */
        tokens.Clear();
        /* the handlers' memory is freed later, after the runtime can no longer call them (AskWindow frees them on a timer) */
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int AddRemove(IntPtr self, long token);
    public void FreeHandlers() { foreach (var h in handlers) h.Free(); handlers.Clear(); }
}
