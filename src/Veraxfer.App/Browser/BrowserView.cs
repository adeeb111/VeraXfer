using System.Runtime.InteropServices;
using Veraxfer.App.Ask;
using Veraxfer.Engine.Web;
using static Veraxfer.App.Ask.WebView2Host;

namespace Veraxfer.App.Browser;

/// <summary>A file a page offered, for VeraXfer's own engine. The cookies are the ones the browser would send for this one address.</summary>
internal sealed record BrowserFile(Uri Url, string Name, Uri? Referrer, string? Cookies, string? UserAgent)
{
    public override string ToString() => "BrowserFile";
}

/// <summary>
/// A website in one of VeraXfer's windows: the Edge engine already in Windows (WebView2), called the way Ask calls it, with a
/// profile of its own that no other browser shares. Every download is stopped and offered to VeraXfer, except what only the
/// browser can give (a file the page made, or the answer to a form). Slot numbers: the interface order in Microsoft's
/// WebView2 library; a derived interface goes on where its base ends. 64-bit only, like VeraXfer. Used on the window's thread.
/// </summary>
internal sealed class BrowserView : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutLongFn(IntPtr self, out long v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetCookiesFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string uri, IntPtr handler);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AtFn(IntPtr self, uint index, out IntPtr v);

    private readonly IntPtr _hwnd;
    private readonly List<Handler> _handlers = new();
    private readonly List<(int Slot, long Token)> _tokens = new();
    /* Addresses asked for by sending a form: their answer can't be asked for again. */
    private readonly HashSet<string> _forms = new(StringComparer.Ordinal);
    private IntPtr _env, _ctl, _wv;
    private string? _userAgent;
    private System.Windows.Forms.Timer? _wait;

    public BrowserView(IntPtr hwnd) => _hwnd = hwnd;

    public Action? Ready { get; set; }
    public Action<string>? Failed { get; set; }
    /// <summary>The address, the title or whether it loads has changed.</summary>
    public Action? Changed { get; set; }
    public Action<string>? Said { get; set; }
    public Action<BrowserFile>? Offered { get; set; }
    /// <summary>Where a file the browser saves itself goes; null when it isn't saved (the caller says why).</summary>
    public Func<string, string?>? SaveTo { get; set; }
    /// <summary>The browser saves a file itself: where, from where, bytes so far.</summary>
    public Action<string, long>? Saving { get; set; }
    /// <summary>It is there, or (null path) why it isn't.</summary>
    public Action<string?, Uri, string>? Saved { get; set; }
    /// <summary>The page opens a window after a click (often a sign-in): the caller makes one and starts its view with this.</summary>
    public Action<Action<BrowserView>, Action>? WindowWanted { get; set; }
    public Action? CloseWanted { get; set; }

    public bool Closed { get; private set; }
    public bool Loading { get; private set; }
    public int BeingSaved { get; private set; }
    /// <summary>The next file is saved by the browser: for a site that gives it to nobody else.</summary>
    public bool KeepNext { get; set; }
    public string Address => _wv == IntPtr.Zero ? "" : Text(_wv, 4) ?? "";
    public string Title => _wv == IntPtr.Zero ? "" : Text(_wv, 48) ?? "";
    public bool CanGoBack => Flag(_wv, 38);
    public bool CanGoForward => Flag(_wv, 39);
    internal IntPtr Raw => _wv;

    private static string? Text(IntPtr obj, int slot) => Slot<OutPtrFn>(obj, slot)(obj, out var p) >= 0 ? TakeString(p) : null;
    private static bool Flag(IntPtr obj, int slot) => obj != IntPtr.Zero && Slot<OutUIntFn>(obj, slot)(obj, out var v) >= 0 && v != 0;

    private Handler On(Action<IntPtr, IntPtr> what)
    {
        var h = new Handler((a, b) => { if (!Closed) what(a, b); });
        _handlers.Add(h);
        return h;
    }

    private void Add(int slot, Action<IntPtr, IntPtr> what)
    {
        if (Slot<AddFn>(_wv, slot)(_wv, On(what).Ptr, out var token) >= 0) _tokens.Add((slot + 1, token));
    }

    /// <summary>Starts the browser with its profile in this folder. <see cref="Ready"/> or <see cref="Failed"/> follows.</summary>
    public void Start(string profile)
    {
        if (Closed) return;
        /* Ask starts its browser with arguments for one small page of its own: never while those are set. */
        if (Starting)
        {
            _wait ??= new System.Windows.Forms.Timer { Interval = 100 };
            _wait.Tick += Again;
            _wait.Start();
            return;
            void Again(object? s, EventArgs e) { _wait.Stop(); _wait.Tick -= Again; Start(profile); }
        }
        if (RuntimeDir(out var version) is not { } dir) { Fail("Microsoft Edge WebView2 isn't on this PC. It comes with Windows 11 and with Edge."); return; }
        var mod = LoadLibraryW(ClientDll(dir));
        var f = mod == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(mod, "CreateWebViewEnvironmentWithOptionsInternal");
        if (f == IntPtr.Zero) { Fail("VeraXfer can't start WebView2 " + version + "."); return; }
        var create = (CreateEnvFn)Marshal.GetDelegateForFunctionPointer(f, typeof(CreateEnvFn));
        Starting = true;
        /* not On(...): the flag goes down also when this window was closed meanwhile */
        var made = new Handler((hr, e) =>
        {
            Starting = false;
            if (Closed) return;
            if ((int)(long)hr < 0 || e == IntPtr.Zero) { Fail($"WebView2 didn't start (0x{(int)(long)hr:X8})."); return; }
            StartIn(e);
        });
        _handlers.Add(made);
        var r = create(true, 0, profile, IntPtr.Zero, made.Ptr);
        if (r < 0) { Starting = false; Fail($"WebView2 didn't start (0x{r:X8})."); }
    }

    /// <summary>A second window of the same browser, with the same sign-ins.</summary>
    public void StartBeside(BrowserView first) => StartIn(first._env);

    private void StartIn(IntPtr env)
    {
        AddRef(env);
        _env = env;
        var made = new Handler((hr, c) =>
        {
            if ((int)(long)hr < 0 || c == IntPtr.Zero) { if (!Closed) Fail($"WebView2 couldn't show a page (0x{(int)(long)hr:X8})."); return; }
            /* closed while it was being made: nobody else would close it */
            if (Closed) { Slot<VoidFn>(c, 24)(c); return; }
            AddRef(c);
            _ctl = c;
            Slot<OutPtrFn>(_ctl, 25)(_ctl, out _wv);
            if (Setup()) Ready?.Invoke();
        });
        _handlers.Add(made);
        var r = Slot<HwndFn>(_env, 3)(_env, _hwnd, made.Ptr);
        if (r < 0) Fail($"WebView2 couldn't show a page (0x{r:X8}).");
    }

    private void Fail(string why) => Failed?.Invoke(why);

    private bool Setup()
    {
        /* ICoreWebView2_4: downloads. Without it a file would land outside VeraXfer, so an older one isn't used at all. */
        var iid4 = new Guid("20d02d59-6df2-42dc-bd06-f98a694b1302");
        if (Slot<QiFn>(_wv, 0)(_wv, ref iid4, out var wv4) < 0 || wv4 == IntPtr.Zero) { Fail("This WebView2 is too old. Update Microsoft Edge."); return false; }
        Release(ref _wv);
        _wv = wv4;
        if (Slot<OutPtrFn>(_wv, 3)(_wv, out var s) >= 0 && s != IntPtr.Zero)
        {
            Slot<IntFn>(s, 6)(s, 0);   /* no messages from a page to VeraXfer */
            Slot<IntFn>(s, 12)(s, 0);  /* no DevTools */
            Slot<IntFn>(s, 16)(s, 0);  /* no host objects */
            var iid4s = new Guid("cb56846c-4168-4d53-b04f-03b6d6796ff2");
            if (Slot<QiFn>(s, 0)(s, ref iid4s, out var s4) >= 0 && s4 != IntPtr.Zero)
            {
                _userAgent = Text(s4, 21);
                Slot<IntFn>(s4, 26)(s4, 0);   /* passwords are never kept */
                Slot<IntFn>(s4, 28)(s4, 0);   /* nor what is typed in forms */
                Release(ref s4);
            }
            Release(ref s);
        }
        Add(7, (_, args) =>   /* NavigationStarting: websites only, no file of this PC, no other program */
        {
            var to = Text(args, 3);
            if (to == "about:blank" || Uri.TryCreate(to, UriKind.Absolute, out var u) && (BrowserAddress.MayOpen(u) || u.Scheme == "blob")) { Loading = true; Changed?.Invoke(); return; }
            Slot<IntFn>(args, 8)(args, 1);
            Said?.Invoke("That link is not a website, so it was not opened.");
        });
        Add(15, (_, _) => { Loading = false; Changed?.Invoke(); });
        Add(11, (_, _) => Changed?.Invoke());
        Add(13, (_, _) => Changed?.Invoke());
        Add(46, (_, _) => Changed?.Invoke());
        /* PermissionRequested. "Several files" (7) is let through: the browser's own question can stay out of sight, and until it
           is answered (or once it is refused) every later download of that page does nothing. The window keeps count instead.
           Camera, place and the rest are refused. Neither answer is remembered. */
        Add(23, (_, args) =>
        {
            var several = Slot<OutUIntFn>(args, 4)(args, out var kind) >= 0 && kind == 7;
            var iid3 = new Guid("e61670bc-3dce-4177-86d2-c629ae3cb6ac");
            if (Slot<QiFn>(args, 0)(args, ref iid3, out var args3) >= 0 && args3 != IntPtr.Zero) { Slot<IntFn>(args3, 12)(args3, 0); Release(ref args3); }
            Slot<IntFn>(args, 7)(args, several ? 1 : 2);
        });
        Add(25, (_, args) =>
        {
            Slot<OutUIntFn>(args, 3)(args, out var kind);
            if (kind == 0) Fail("The browser stopped. Close this window and open it again.");
            else Said?.Invoke("The page stopped. Press Reload.");
        });
        Add(44, (_, args) => OnNewWindow(args));
        Add(59, (_, _) => CloseWanted?.Invoke());
        Slot<FilterFn>(_wv, 57)(_wv, "*", 1);   /* pages only, to know which ones answer a form */
        Add(55, (_, args) =>
        {
            if (Slot<OutPtrFn>(args, 3)(args, out var req) < 0 || req == IntPtr.Zero) return;
            var (uri, method) = (Text(req, 3), Text(req, 5));
            Release(ref req);
            if (uri == null) return;
            if (method is null or "GET") _forms.Remove(uri);
            else { if (_forms.Count > 200) _forms.Clear(); _forms.Add(uri); }
        });
        Add(75, (_, args) => OnDownload(args));
        Resize();
        Slot<IntFn>(_ctl, 4)(_ctl, 1);
        return true;
    }

    private void OnNewWindow(IntPtr args)
    {
        /* A window nobody clicked for is an advert. */
        if (!Flag(args, 8) || WindowWanted == null)
        {
            Slot<IntFn>(args, 6)(args, 1);
            Said?.Invoke("The page tried to open a window. It was not opened.");
            return;
        }
        if (Slot<OutPtrFn>(args, 9)(args, out var deferral) < 0 || deferral == IntPtr.Zero) { Slot<IntFn>(args, 6)(args, 1); return; }
        AddRef(args);
        void Answer(IntPtr window)
        {
            if (args == IntPtr.Zero) return;
            if (window != IntPtr.Zero) Slot<PtrFn>(args, 4)(args, window);
            Slot<IntFn>(args, 6)(args, 1);
            Slot<VoidFn>(deferral, 3)(deferral);
            Release(ref deferral);
            Release(ref args);
        }
        WindowWanted(view => Answer(view._wv), () => Answer(IntPtr.Zero));
    }

    private void OnDownload(IntPtr args)
    {
        if (Slot<OutPtrFn>(args, 3)(args, out var op) < 0 || op == IntPtr.Zero) { Slot<IntFn>(args, 5)(args, 1); return; }
        var address = Text(op, 9);
        var name = Path.GetFileName(Text(args, 6) ?? "");
        var known = Uri.TryCreate(address, UriKind.Absolute, out var url);
        var who = known ? BrowserAddress.Who(url!, _forms.Contains(address!), KeepNext) : BrowserFetch.Nobody;
        var to = who == BrowserFetch.Browser ? SaveTo?.Invoke(name) : null;
        KeepNext = false;
        /* the browser's own download list never opens: VeraXfer shows what happens */
        Slot<IntFn>(args, 9)(args, 1);
        if (to == null)
        {
            Slot<IntFn>(args, 5)(args, 1);
            Release(ref op);
            if (who == BrowserFetch.VeraXfer) Offer(url!, name);
            else if (who == BrowserFetch.Nobody) Said?.Invoke("That download is not from a website, so it was not taken.");
            return;
        }
        Slot<StrFn>(args, 7)(args, to);
        BeingSaved++;
        Saving?.Invoke(to, 0);
        var ended = false;
        Slot<AddFn>(op, 3)(op, On((_, _) => { if (!ended && Slot<OutLongFn>(op, 13)(op, out var n) >= 0) Saving?.Invoke(to, n); }).Ptr, out _);
        Slot<AddFn>(op, 7)(op, On((_, _) =>
        {
            if (ended || Slot<OutUIntFn>(op, 16)(op, out var state) < 0 || state == 0) return;
            ended = true;
            BeingSaved--;
            Slot<OutUIntFn>(op, 17)(op, out var why);
            Saved?.Invoke(state == 2 ? to : null, url!, state == 2 ? "" : Reason(why));
        }).Ptr, out _);
    }

    private static string Reason(uint why) => why switch
    {
        3 => "the disk is full",
        1 or 2 or 4 or 8 => "Windows didn't let it be written",
        6 or 9 => "Windows says it is not safe",
        >= 12 and <= 15 => "the connection was lost",
        20 or 22 => "the site refused it",
        26 or 27 => "it was stopped",
        _ => "the site didn't send all of it",
    };

    private void Offer(Uri url, string name)
    {
        var from = Uri.TryCreate(Address, UriKind.Absolute, out var page) ? BrowserAddress.Referrer(page, url) : null;
        void Give(string? cookies) => Offered?.Invoke(new BrowserFile(url, name, from, cookies, _userAgent));
        if (Slot<OutPtrFn>(_wv, 66)(_wv, out var jar) < 0 || jar == IntPtr.Zero) { Give(null); return; }
        var asked = Slot<GetCookiesFn>(jar, 5)(jar, url.AbsoluteUri, On((hr, list) => Give((int)(long)hr < 0 || list == IntPtr.Zero ? null : BrowserAddress.CookieHeader(Cookies(list)))).Ptr);
        Release(ref jar);
        if (asked < 0) Give(null);
    }

    private static List<(string, string)> Cookies(IntPtr list)
    {
        var all = new List<(string, string)>();
        if (Slot<OutUIntFn>(list, 3)(list, out var count) < 0) return all;
        for (uint i = 0; i < count; i++)
        {
            if (Slot<AtFn>(list, 4)(list, i, out var c) < 0 || c == IntPtr.Zero) continue;
            all.Add((Text(c, 3) ?? "", Text(c, 4) ?? ""));
            Release(ref c);
        }
        return all;
    }

    public void Open(Uri address) { if (_wv != IntPtr.Zero && BrowserAddress.MayOpen(address)) { Slot<StrFn>(_wv, 5)(_wv, address.AbsoluteUri); Focus(); } }
    public void Back() { if (CanGoBack) Slot<VoidFn>(_wv, 40)(_wv); }
    public void Forward() { if (CanGoForward) Slot<VoidFn>(_wv, 41)(_wv); }
    public void Reload() { if (_wv != IntPtr.Zero) Slot<VoidFn>(_wv, 31)(_wv); }
    public void Focus() { if (_ctl != IntPtr.Zero) Slot<IntFn>(_ctl, 12)(_ctl, 0); }
    /// <summary>The window moved: menus and lists the page opens follow it.</summary>
    public void Moved() { if (_ctl != IntPtr.Zero) Slot<VoidFn>(_ctl, 23)(_ctl); }

    public void Resize()
    {
        if (_ctl == IntPtr.Zero) return;
        GetClientRect(_hwnd, out var r);
        Slot<RectFn>(_ctl, 6)(_ctl, r);
    }

    /// <summary>Forgets every sign-in, cookie and page this browser kept. <paramref name="done"/> says whether it worked.</summary>
    public void Forget(Action<bool> done)
    {
        var iid13 = new Guid("f75f09a8-667e-4983-88d6-c8773f315e84");
        var iidProfile2 = new Guid("fa740d4b-5eae-4344-a8ad-74be31925397");
        IntPtr wv13 = IntPtr.Zero, profile = IntPtr.Zero, profile2 = IntPtr.Zero;
        var asked = -1;
        if (_wv != IntPtr.Zero && Slot<QiFn>(_wv, 0)(_wv, ref iid13, out wv13) >= 0 && wv13 != IntPtr.Zero
            && Slot<OutPtrFn>(wv13, 105)(wv13, out profile) >= 0 && profile != IntPtr.Zero
            && Slot<QiFn>(profile, 0)(profile, ref iidProfile2, out profile2) >= 0 && profile2 != IntPtr.Zero)
            asked = Slot<PtrFn>(profile2, 12)(profile2, On((hr, _) => done((int)(long)hr >= 0)).Ptr);
        Release(ref profile2);
        Release(ref profile);
        Release(ref wv13);
        if (asked < 0) done(false);
    }

    /// <summary>Closes the page and lets go of the browser. Its handlers' memory goes 30 s later: the runtime may still call one.</summary>
    public void Dispose()
    {
        if (Closed) return;
        Closed = true;
        _wait?.Dispose();
        if (_wv != IntPtr.Zero) foreach (var (slot, token) in _tokens) Slot<AddRemove>(_wv, slot)(_wv, token);
        if (_ctl != IntPtr.Zero) Slot<VoidFn>(_ctl, 24)(_ctl);
        Release(ref _wv);
        Release(ref _ctl);
        Release(ref _env);
        var later = new System.Windows.Forms.Timer { Interval = 30_000 };
        later.Tick += (_, _) => { later.Dispose(); foreach (var h in _handlers) h.Free(); _handlers.Clear(); };
        later.Start();
    }
}
