using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App.Ask;

/// <summary>
/// Ask: MindBot's own screens (Chat, Memory, Academy) in a WebView2 window, with VeraXfer as its hands. Nothing starts
/// until the window opens; closing it closes the browser. The page reaches VeraXfer only by named calls. A download or
/// transfer goes through the same actions AI apps use (<see cref="AgentDesk"/>), and VeraXfer asks first, on a strip it
/// draws below the page: the page can't answer for you. No AI model, nothing sent anywhere but the transfers you allow.
/// </summary>
internal sealed class AskWindow : Form
{
    private readonly JobManager _manager;
    private readonly AgentDesk _desk;
    private WebView2Host? _view;
    private string? _fail;
    private static AskWindow? _open;

    public static AskWindow Open(JobManager manager, IWin32Window owner)
    {
        if (_open is { IsDisposed: false } w)
        {
            /* open already, hidden, for AI agents: now it shows */
            if (!w.Visible) { w.Show(owner); AskLog.Write("shown"); return w; }
            if (w.WindowState == FormWindowState.Minimized) w.WindowState = FormWindowState.Normal;
            w.Activate();
            return w;
        }
        _open = new AskWindow(manager);
        _open.Show(owner);
        AskLog.Write("opened");
        return _open;
    }

    /// <summary>
    /// A message for the page from AppDoor (an agent's question, or "make the abilities"). Ask opens hidden when it isn't open,
    /// and closes again after <see cref="RestAfterMs"/> with nothing to do. On the window's thread.
    /// </summary>
    public static void ForAgents(JobManager manager, JsonObject m)
    {
        var w = _open is { IsDisposed: false } open ? open : null;
        if (w == null)
        {
            w = _open = new AskWindow(manager);
            /* never shown: the page runs in it all the same */
            _ = w.Handle;
            AskLog.Write("opened hidden, for AI agents");
            w.Begin();
            w._idle.Start();
        }
        w.Agent(m);
    }

    private readonly Queue<JsonObject> _forPage = new();
    private bool _pageReady;

    private void Agent(JsonObject m)
    {
        if (_resting) Wake();
        if (_pageReady) Post(m); else _forPage.Enqueue(m);
    }

    private AskWindow(JobManager manager)
    {
        _manager = manager;
        /* You are the one asking, so Ask may act, with only the calls it needs; each one still waits for Run on the strip. */
        _desk = AgentDesk.ForAsk(manager, OnWindowAsync, ApproveAsync);
        Text = "Ask VeraXfer";
        Icon = Owner?.Icon;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        MinimizeBox = true;
        MaximizeBox = true;
        BackColor = Theme.Background;
        Font = Theme.Body;
        var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        MinimumSize = new Size(LogicalToDeviceUnits(380), LogicalToDeviceUnits(460));
        /* where the person left it, if that is still on a screen; otherwise in the corner */
        var kept = _manager.Settings.AskWindow;
        var was = kept is { Length: 4 } ? new Rectangle(kept[0], kept[1], kept[2], kept[3]) : Rectangle.Empty;
        if (was.Width >= MinimumSize.Width && was.Height >= MinimumSize.Height && Screen.AllScreens.Any(sc => sc.WorkingArea.Contains(was)))
            Bounds = was;
        else
        {
            ClientSize = new Size(Math.Min(LogicalToDeviceUnits(600), wa.Width - LogicalToDeviceUnits(48)), Math.Min(LogicalToDeviceUnits(760), wa.Height - LogicalToDeviceUnits(48)));
            Location = new Point(wa.Right - Width - LogicalToDeviceUnits(24), wa.Bottom - Height - LogicalToDeviceUnits(24));
        }
        Theme.ApplyChrome(this, Theme.Background);
        _trim.Tick += (_, _) => { _trim.Stop(); _view?.Trim(); };
        _idle.Tick += (_, _) => { _idle.Stop(); Rest(); };
        try { Icon = new Icon(typeof(AskWindow).Assembly.GetManifestResourceStream("VeraXfer.icon")!); }
        catch (ArgumentException) { }
    }

    // ---- the page ------------------------------------------------------------------------------------------------------

    /// <summary>The page: the copy inside VeraXfer.exe, unpacked into the data folder (MindBot's files once per MindBot
    /// version, the page's own once per build: PageCopy). Null when it couldn't be.</summary>
    public static PageSite? Folder()
    {
        lock (UnpackGate) return _unpacked ??= Unpack();
    }
    private static readonly object UnpackGate = new();
    private static PageSite? _unpacked;

    /// <summary>Unpacks the page in the background, so Ask opens at once the first time.</summary>
    public static void Warm() => _ = Task.Run(() =>
    {
        try { Folder(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AskLog.Write("page folder: " + ex.Message); }
    });

    internal static PageSite? Unpack()
    {
        using var rs = typeof(AskWindow).Assembly.GetManifestResourceStream("VeraXfer.ask.zip");
        if (rs == null) return null;
        var sw = Stopwatch.StartNew();
        var site = PageCopy.Unpack(rs, Path.Combine(AppPaths.Root, "ask-page"), AskLog.Write);
        AskLog.Write($"page ready in {sw.ElapsedMilliseconds} ms");
        return site;
    }

    /// <summary>Shown to you at least once (not only opened hidden for agents).</summary>
    private bool _shown;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _shown = true;
        /* Its size settles once it has a handle (scaling, frame): keep the whole window, title bar included, on the screen. */
        var area = Screen.FromControl(this).WorkingArea;
        if (WindowState == FormWindowState.Normal && !area.Contains(Bounds))
        {
            var w = Math.Min(Width, area.Width);
            var h = Math.Min(Height, area.Height);
            Bounds = new Rectangle(Math.Clamp(Left, area.Left, area.Right - w), Math.Clamp(Top, area.Top, area.Bottom - h), w, h);
        }
        Begin();
    }

    private bool _begun;

    private void Begin()
    {
        if (_begun) return;
        _begun = true;
        _ = Task.Run(() =>
        {
            PageSite? f = null;
            try { f = Folder(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AskLog.Write("page folder: " + ex.Message); }
            try { if (!IsDisposed) BeginInvoke(() => StartView(f)); } catch (InvalidOperationException) { }
        });
    }

    private void StartView(PageSite? folder)
    {
        if (IsDisposed) return;
        if (folder == null || !File.Exists(Path.Combine(folder.Site, folder.Start))) { _fail = "The Ask page isn't in this VeraXfer.exe."; Invalidate(); return; }
        _kept = folder;
        _resting = false;
        _fail = null;
        try { Directory.CreateDirectory(VoiceFolder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _view = new WebView2Host(Handle, folder.Site, _waking ? folder.Start + "#wake" : folder.Start) { BottomInset = _showing != null ? _strip!.Height : 0, VoiceFolder = VoiceFolder, Voice = VoiceOn };
        _waking = false;
        _view.Message = OnMessage;
        _view.Failed = why => { _fail = why; Invalidate(); };
        var data = Path.Combine(AppPaths.Root, "ask-webview");
        try { Directory.CreateDirectory(data); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _view.Start(data);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); _view?.Resize(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var say = _fail ?? (_resting ? RestText : null);
        if (say == null) return;
        TextRenderer.DrawText(e.Graphics, say, Theme.Body, Rectangle.Inflate(ClientRectangle, -24, -24), Theme.Text,
            TextFormatFlags.WordBreak | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        AskLog.Write("closed (" + e.CloseReason + ")");
        /* where you left it; a window opened only for agents was never yours to place */
        if (_shown)
        {
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _manager.Settings.AskWindow = new[] { b.X, b.Y, b.Width, b.Height };
            _manager.SaveSettings();
        }
        _closing.Cancel();
        base.OnFormClosed(e);
        if (_open == this) _open = null;
        _idle.Stop();
        _trim.Stop();
        _stripTick.Stop();
        /* whatever still waits for Run is no */
        while (_waitingOk.Count > 0) _waitingOk.Dequeue().Answer.TrySetResult(false);
        _showing?.Answer.TrySetResult(false);
        CloseView();
        _idle.Dispose();
        _trim.Dispose();
        _stripTick.Dispose();
    }

    private void CloseView()
    {
        _pageReady = false;
        AppDoorHost.PageGone("Ask closed before it answered.");
        /* other apps Ask started end with its page */
        foreach (var l in _links.Values) l.Dispose();
        _links.Clear();
        var v = _view;
        _view = null;
        if (v == null) return;
        v.Dispose();
        /* the runtime may still call a handler for a moment while it shuts down: their memory goes 30 s later */
        var t = new System.Windows.Forms.Timer { Interval = 30000 };
        t.Tick += (_, _) => { t.Stop(); t.Dispose(); v.FreeHandlers(); };
        t.Start();
    }

    // ---- resting: 3 minutes in the background and the browser closes; coming back wakes it with the chat as it was ----

    public const int RestAfterMs = 180_000;
    private const string RestText = "Ask is resting, to keep VeraXfer light.\nClick here to wake it. The chat comes back as it was.";
    private readonly System.Windows.Forms.Timer _idle = new() { Interval = RestAfterMs };
    private readonly System.Windows.Forms.Timer _trim = new() { Interval = 4000 };
    private PageSite? _kept;
    private bool _resting, _waking;
    private int _working;

    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (_view != null) { _idle.Stop(); _idle.Start(); } }
    protected override void OnActivated(EventArgs e) { base.OnActivated(e); _idle.Stop(); if (_resting) Wake(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (_resting) Wake(); }

    private void Rest()
    {
        if (_view == null || _resting || IsDisposed) return;
        /* never while a call is answered or a start waits for Run */
        if (_working > 0 || _showing != null || _phoneOn || _forPage.Count > 0) { _idle.Start(); return; }
        /* opened only for agents, and nothing to do: it closes */
        if (!_shown) { Close(); return; }
        _trim.Stop();
        CloseView();
        _resting = true;
        AskLog.Write("resting: the browser closed after 3 min in the background");
        Invalidate();
    }

    private void Wake()
    {
        if (!_resting || IsDisposed) return;
        _resting = false;
        _waking = true;
        Invalidate();
        StartView(_kept);
    }

    // ---- the bridge: named calls, each answered once ----------------------------------------------------------------------

    private void Post(JsonObject m) { if (!IsDisposed) _view?.Post(m.ToJsonString()); }

    private void Reply(JsonNode? id, bool ok, JsonNode? data)
    {
        if (_working > 0) _working--;
        Post(new JsonObject { ["t"] = "reply", ["id"] = id?.DeepClone(), ["ok"] = ok, ["data"] = data });
    }

    private void OnMessage(string raw)
    {
        /* a line to another app (a tool call) is short; its answers come the other way */
        if (raw.StartsWith("{\"t\":\"appLine\"", StringComparison.Ordinal) && raw.Length > 1_048_576) return;
        /* a model call carries what is sent to the model (the question and the parts of files found for it); everything else is short */
        /* the abilities agents get, made once per catalog; an answer to an agent's question */
        if (raw.StartsWith("{\"t\":\"agents-manifest\"", StringComparison.Ordinal)) { if (raw.Length > 4_000_000) return; }
        else if (raw.StartsWith("{\"t\":\"agent-answer\"", StringComparison.Ordinal)) { if (raw.Length > 1_048_576) return; }
        else if (raw.Length > (raw.Contains("\"name\":\"model\"", StringComparison.Ordinal) ? 2_200_000 : raw.StartsWith("{\"t\":\"appLine\"", StringComparison.Ordinal) ? 1_048_576 : raw.Contains("\"name\":\"tg\"", StringComparison.Ordinal) ? 70000 : 20000)) return;
        JsonObject? m;
        try { m = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return; }
        if (m == null) return;
        var t = S(m, "t");
        if (t == "turn") { _trim.Stop(); _trim.Start(); }
        if (t == "appLine") { if (_links.TryGetValue(S(m, "id"), out var link)) link.Send(S(m, "line")); return; }
        if (t == "appClose") { if (_links.Remove(S(m, "id"), out var gone)) gone.Dispose(); return; }
        if (t == "voice") { VoiceSwitch(m["on"] is JsonValue on && on.TryGetValue<bool>(out var b) && b); return; }
        if (t == "error") { AskLog.Write("page: " + new string(S(m, "text").Where(c => !char.IsControl(c)).Take(300).ToArray())); return; }
        if (t == "agents-ready")
        {
            _pageReady = true;
            while (_forPage.Count > 0) Post(_forPage.Dequeue());
        }
        if (t == "agents-manifest") { AskLog.Write($"appdoor: abilities made ({S(m, "json").Length:N0} chars)"); AppDoorHost.Manifest(S(m, "json")); return; }
        if (t == "agent-answer")
        {
            if (m["id"] is JsonValue iv && iv.TryGetValue<long>(out var aid)) AppDoorHost.Answered(aid, m["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var aok) && aok, S(m, "result"));
            if (!_shown) { _idle.Stop(); _idle.Start(); }
            return;
        }
        if (t == "phone") { _phoneOn = m["on"] is JsonValue pv && pv.TryGetValue<bool>(out var pb) && pb; AskLog.Write(_phoneOn ? "phone: answering" : "phone: off"); return; }
        if (t != "call") return;
        /* the phone's long wait for messages is not work in progress: it is always there while the phone is on */
        if (S(m, "name") == "tg") { _ = TelegramAsync(m["id"], m["args"] as JsonObject ?? new JsonObject()); return; }
        _working++;
        var id = m["id"];
        var args = m["args"] as JsonObject ?? new JsonObject();
        switch (S(m, "name"))
        {
            case "registry": Reply(id, true, Registry()); return;
            case "agentCatalog": Reply(id, true, AppDoorHost.CatalogForPage()); return;
            case "status": Reply(id, true, Status()); return;
            case "run": _ = RunAsync(id, args); return;
            case "measure": Reply(id, true, Measure()); return;
            case "model": _ = ModelAsync(id, args); return;
            case "addModel": AddModel(id, args); return;
            case "voicePack": _ = VoicePackAsync(id); return;
            case "apps": Apps(id); return;
            case "phone": Phone(id); return;
            case "appOpen": AppOpen(id, S(args, "id")); return;
            case "appYes": AppYes(id, S(args, "id")); return;
            case "read": Reply(id, ReadPart(args, out var part), part); return;
            case "hang": AskLog.Write($"MindBot held the page {S(args, "ms")} ms"); Reply(id, true, ""); return;
        }
        Reply(id, false, "Unknown call.");
    }

    private static string S(JsonObject? o, string k) => o?[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>Runs one of VeraXfer's actions for the page. A file to send is named by the page and looked for in the download folder only.</summary>
    private async Task RunAsync(JsonNode? id, JsonObject a)
    {
        var call = S(a, "call");
        var args = a["args"] as JsonObject ?? new JsonObject();
        if (call == "send" && S(args, "file") is { Length: > 0 } name && !Path.IsPathFullyQualified(name))
        {
            if (SegmentedDownloader.SafeName(name) != name) { Reply(id, false, "That isn't a file name I can use."); return; }
            args["file"] = Path.Combine(_manager.Settings.DefaultFolder, name);
        }
        AgentResult r;
        using (var doc = JsonDocument.Parse(args.ToJsonString()))
            r = await _desk.CallAsync(call, doc.RootElement.Clone(), _closing.Token);
        if (IsDisposed) return;
        JsonNode? data;
        try { data = JsonNode.Parse(r.Text); }
        catch (JsonException) { data = r.Text; }
        Reply(id, r.Ok, r.Ok ? data : r.Text);
    }

    private Task<object?> OnWindowAsync(Func<object?> step)
    {
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Run()
        {
            try { done.SetResult(step()); }
            catch (Exception ex) { done.SetException(ex); }
        }
        if (IsDisposed) done.SetException(new AgentRefusedException("Ask is closed."));
        else if (InvokeRequired)
        {
            try { BeginInvoke(Run); }
            catch (InvalidOperationException) { done.TrySetException(new AgentRefusedException("Ask is closed.")); }
        }
        else Run();
        return done.Task;
    }

    /// <summary>What MindBot is given: VeraXfer's own names and numbers, nothing written for it.</summary>
    private JsonObject Registry()
    {
        string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        var s = _manager.Settings;
        var status = Status();
        var files = new JsonArray();
        try
        {
            foreach (var f in new DirectoryInfo(s.DefaultFolder).EnumerateFiles().Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(f => f.LastWriteTimeUtc).Take(200))
                files.Add(f.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return new JsonObject
        {
            ["version"] = typeof(AskWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "dev",
            ["about"] = "Ask: the chat inside VeraXfer. It downloads links and sends files to your servers when you press Run, and says what your transfers are doing.",
            ["help"] = "Paste a link to download it, say \"send report.pdf to web1\", or ask \"what's downloading?\". I only understand English.",
            ["greeting"] = "Hi. Paste a link to download, or tell me what to send where.",
            ["folder"] = s.DefaultFolder,
            ["servers"] = new JsonArray(s.Destinations.Select(d => (JsonNode?)new JsonObject { ["name"] = d.Name, ["kind"] = d.Protocol.ToString(), ["host"] = d.Host }).ToArray()),
            ["files"] = files,
            ["apps"] = AppList(),
            ["phone"] = PhoneLine.Set,
            ["transfers"] = status["transfers"]!.DeepClone(),
            ["history"] = status["history"]!.DeepClone(),
            ["colors"] = new JsonObject
            {
                ["bg"] = Hex(Theme.Background), ["card"] = Hex(Theme.Surface), ["ink"] = Hex(Theme.Text), ["muted"] = Hex(Theme.Muted),
                ["line"] = Hex(Theme.Border), ["blue"] = Hex(Theme.Accent), ["soft"] = Hex(Theme.AccentTint),
            },
        };
    }

    /// <summary>
    /// For "why is it slow?": each running transfer's own figures and Transfer Doctor's verdict, as VeraXfer shows them.
    /// Nothing is started or changed.
    /// </summary>
    private JsonObject Measure() => AgentDesk.Measure(_manager);

    private ModelWire? _wireOnce;
    private ModelWire Wire => _wireOnce ??= new ModelWire(_manager.Secrets);

    /// <summary>One call to a model for MindBot (mindbot/models' Wire). The key is added here; the page never has it.</summary>
    private async Task ModelAsync(JsonNode? id, JsonObject a)
    {
        var body = a["body"] is JsonNode b && b.GetValueKind() != JsonValueKind.Null ? b.ToJsonString() : null;
        try
        {
            var text = await Wire.CallAsync(S(a, "provider"), S(a, "base") is { Length: > 0 } x ? x : null, S(a, "path"), body, _closing.Token);
            JsonNode? data;
            try { data = JsonNode.Parse(text); }
            catch (JsonException) { data = null; }
            if (!IsDisposed) Reply(id, data != null, data ?? "the answer wasn't JSON");
        }
        catch (ModelWireException ex) { if (!IsDisposed) Reply(id, false, ex.Message); }
        catch (OperationCanceledException) { }
    }

    /// <summary>VeraXfer's own dialog for adding or removing a model: the key is typed there, never in the page.</summary>
    private void AddModel(JsonNode? id, JsonObject a)
    {
        using var d = new AddModelDialog(Wire, a["list"] as JsonArray);
        if (d.ShowDialog(this) != DialogResult.OK) { Reply(id, true, new JsonObject()); return; }
        Reply(id, true, new JsonObject { ["put"] = d.Entry, ["remove"] = new JsonArray(d.Removed.Select(r => (JsonNode?)r).ToArray()) });
    }

    /* MindBot's English voice pack (mindbot/speech ENGLISH): the one file VeraXfer fetches for voice, fixed here, not
       taken from the page */
    private static readonly Uri VoiceUrl = new("https://ccoreilly.github.io/vosk-browser/models/vosk-model-small-en-us-0.15.tar.gz");
    private const long VoiceBytes = 41184862;
    private const string VoiceSha = "f0b24bb92a48ca575b6a96500d6b543f0f079c573dfe85bbe16001fc0404e1d8";
    private const string VoiceFile = "english.tar.gz";
    internal static string VoiceFolder => Path.Combine(AppPaths.Root, "ask-voice");
    private static string VoiceMark => Path.Combine(VoiceFolder, "voice-on");
    /// <summary>Whether voice is on in Ask's Settings, as the page last said: Ask's browser then starts with WebAssembly.</summary>
    internal static bool VoiceOn => File.Exists(VoiceMark);

    /// <summary>The page says voice was turned on or off: remembered, and the browser starts again the way voice needs (once).</summary>
    private void VoiceSwitch(bool on)
    {
        try
        {
            if (on) { Directory.CreateDirectory(VoiceFolder); File.WriteAllText(VoiceMark, ""); }
            else if (File.Exists(VoiceMark) && !LocalFiles.IsLink(VoiceMark)) File.Delete(VoiceMark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AskLog.Write("voice setting: " + ex.Message); return; }
        if (_view == null || _view.Voice == on || _working > 0 || _showing != null) return;
        _ = RestartAsync(on);
    }

    private async Task RestartAsync(bool voice)
    {
        var pid = _view?.BrowserPid ?? 0;
        CloseView();
        AskLog.Write(voice ? "voice on: Ask's browser starts again with WebAssembly" : "voice off: Ask's browser starts again lean");
        /* the runtime keeps the arguments of a browser still running: the new one starts once the old one is gone */
        if (pid != 0)
            try
            {
                using var p = Process.GetProcessById((int)pid);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await p.WaitForExitAsync(cts.Token);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception) { }
        if (IsDisposed || _kept == null) return;
        _waking = true;
        StartView(_kept);
    }

    /// <summary>
    /// The voice pack, for the page to read from VeraXfer's voice address: downloaded once through Transfers (so it is seen,
    /// can be paused and is resumed), kept only if its SHA-256 is MindBot's. 40 MB, only when the person turns voice on and
    /// presses Mic.
    /// </summary>
    private async Task VoicePackAsync(JsonNode? id)
    {
        var path = Path.Combine(VoiceFolder, VoiceFile);
        try
        {
            if (!Have(path))
            {
                if (File.Exists(path) && !LocalFiles.IsLink(path)) File.Delete(path);
                Directory.CreateDirectory(VoiceFolder);
                AskLog.Write("getting the voice pack");
                var job = _manager.AddDownload(new DownloadRequest
                {
                    Url = VoiceUrl, OutputFolder = VoiceFolder, FileName = VoiceFile, ExpectedSha256 = VoiceSha, RequireSha256 = true,
                });
                var until = DateTime.UtcNow.AddMinutes(30);
                while (job.State is not (JobState.Completed or JobState.Failed or JobState.VerificationFailed or JobState.Paused) && !job.Removed && DateTime.UtcNow < until && !IsDisposed)
                    await Task.Delay(500);
                if (job.State != JobState.Completed) { if (!IsDisposed) Reply(id, false, job.Removed ? "The voice pack was removed from Transfers." : job.State == JobState.Paused ? "The voice pack is paused in Transfers. Resume it there, then press Mic again." : "The voice pack didn't arrive: " + (job.Error ?? job.State.ToString())); return; }
            }
            if (!Have(path)) { if (!IsDisposed) Reply(id, false, "That is not the voice pack."); return; }
            if (!IsDisposed) Reply(id, true, new JsonObject { ["url"] = WebView2Host.VoiceOrigin + VoiceFile });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (!IsDisposed) Reply(id, false, "Couldn't get the voice pack: " + ex.Message);
        }
    }

    private static bool Have(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length != VoiceBytes || LocalFiles.IsLink(path)) return false;
        using var f = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)).Equals(VoiceSha, StringComparison.OrdinalIgnoreCase);
    }

    // ---- other apps Ask uses (mindbot/apps): started here, from what the person chose in VeraXfer; each line passes AppGate

    private readonly Dictionary<string, AppLink> _links = new(StringComparer.Ordinal);

    private void Apps(JsonNode? id)
    {
        using var d = new AppsDialog(_manager.Settings.AskApps);
        if (d.ShowDialog(this) != DialogResult.OK) { Reply(id, true, AppList()); return; }
        _manager.Settings.AskApps = d.Apps;
        _manager.SaveSettings();
        foreach (var l in _links.Values) l.Dispose();
        _links.Clear();
        Reply(id, true, AppList());
    }

    private JsonArray AppList() => new(_manager.Settings.AskApps.Select(a => (JsonNode?)new JsonObject { ["id"] = a.Id, ["name"] = a.Name, ["access"] = a.Access }).ToArray());

    private void AppOpen(JsonNode? id, string appId)
    {
        var app = _manager.Settings.AskApps.FirstOrDefault(a => a.Id == appId);
        if (app == null) { Reply(id, false, "That app isn't in Ask's list."); return; }
        if (_links.Remove(appId, out var old)) old.Dispose();
        try
        {
            AppLink? link = null;
            link = AppLink.Start(app,
                line => OnWindow(() => { if (link != null && _links.TryGetValue(appId, out var now) && now == link) Post(new JsonObject { ["t"] = "appLine", ["id"] = appId, ["line"] = line }); }),
                why => OnWindow(() => { if (link != null && _links.TryGetValue(appId, out var now) && now == link) _links.Remove(appId); Post(new JsonObject { ["t"] = "appClose", ["id"] = appId, ["why"] = why }); }),
                /* the very call the app would run, its tool and arguments as sent, asked on the strip */
                held => ApproveAsync(new AgentAction(app.Name, $"Let {app.Name} run {held.Tool} with {held.Arguments}"), _closing.Token));
            _links[appId] = link;
            AskLog.Write($"app {app.Name}: started for Ask ({app.Access})");
            Reply(id, true, "");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            Reply(id, false, ex.Message);
        }
    }

    /// <summary>Runs a step on this window's thread, unless it is closed or closing.</summary>
    private void OnWindow(Action step)
    {
        try { if (!IsDisposed) BeginInvoke(() => { if (!IsDisposed) step(); }); }
        catch (InvalidOperationException) { }
    }

    /// <summary>
    /// The page says a change is coming. Nothing is allowed here: the app's gate holds the call itself when it comes, and the
    /// strip asks for exactly that call, with its real tool and arguments (a label from the page could say anything).
    /// </summary>
    private void AppYes(JsonNode? id, string appId)
    {
        if (!_links.ContainsKey(appId)) { Reply(id, false, "That app isn't running."); return; }
        Reply(id, true, "");
    }

    // ---- Ask on the phone (mindbot/channels, Telegram): VeraXfer keeps the bot's token and makes the requests --------------

    private bool _phoneOn;
    private readonly CancellationTokenSource _closing = new();
    private PhoneWire? _phoneOnce;
    private PhoneWire PhoneLine => _phoneOnce ??= new PhoneWire(_manager.Secrets);

    private void Phone(JsonNode? id)
    {
        using var d = new PhoneDialog(PhoneLine);
        d.ShowDialog(this);
        Reply(id, true, new JsonObject { ["on"] = PhoneLine.Set, ["changed"] = d.Changed });
    }

    private async Task TelegramAsync(JsonNode? id, JsonObject args)
    {
        JsonObject answer;
        try
        {
            var (status, body) = await PhoneLine.CallAsync(S(args, "method"), S(args, "body"), _closing.Token);
            answer = new JsonObject { ["t"] = "reply", ["id"] = id?.DeepClone(), ["ok"] = true, ["data"] = new JsonObject { ["status"] = status, ["body"] = body } };
        }
        catch (PhoneWireException ex) { answer = new JsonObject { ["t"] = "reply", ["id"] = id?.DeepClone(), ["ok"] = false, ["data"] = ex.Message }; }
        catch (OperationCanceledException) { return; }
        if (!IsDisposed) Post(answer);
    }

    private const int MaxRead = 4 * 1048576;

    /// <summary>
    /// A part of one file in the download folder, for MindBot's document readers (what is in a zip, a PDF, a program's
    /// details). Only a plain name in that folder, never through a link, at most 4 MB a call, read only.
    /// </summary>
    private bool ReadPart(JsonObject a, out JsonNode? data)
    {
        data = "I can only read files in your download folder.";
        var name = S(a, "file");
        if (name.Length == 0 || SegmentedDownloader.SafeName(name) != name) return false;
        var path = Path.Combine(_manager.Settings.DefaultFolder, name);
        long at = a["at"] is JsonValue av && av.TryGetValue<long>(out var x) ? x : 0;
        int n = a["length"] is JsonValue lv && lv.TryGetValue<int>(out var y) ? Math.Clamp(y, 0, MaxRead) : 0;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || LocalFiles.IsLink(path) || LocalFiles.IsLink(_manager.Settings.DefaultFolder)) { data = "That file isn't in your download folder."; return false; }
            if (n == 0) { data = new JsonObject { ["size"] = fi.Length }; return true; }
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (at < 0 || at > f.Length) at = f.Length;
            f.Position = at;
            var buf = new byte[(int)Math.Min(n, f.Length - at)];
            f.ReadExactly(buf);
            data = new JsonObject { ["size"] = f.Length, ["b64"] = Convert.ToBase64String(buf) };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            data = "Couldn't read it: " + ex.Message;
            return false;
        }
    }

    /// <summary>The transfers now and the last finished ones, short, for "what's downloading?" and pause or resume by name.</summary>
    private JsonObject Status()
    {
        var now = new JsonArray();
        foreach (var j in _manager.Jobs.Where(j => !j.Removed && !j.DryRun).OrderByDescending(j => j.Added).Take(50))
            now.Add(new JsonObject
            {
                ["id"] = j.Id.ToString(), ["file"] = j.DisplayName,
                ["kind"] = j.Kind switch { JobKind.Download => "download", JobKind.Upload => "upload", JobKind.RemoteFetch => "fetch", _ => "transfer" },
                ["state"] = j.State.ToString(), ["done"] = j.State == JobState.Completed && j.TotalBytes is { } all ? all : j.ProgressBytes, ["total"] = j.TotalBytes,
                ["servers"] = new JsonArray(j.Deliveries.Select(d => (JsonNode?)d.Destination.Name).ToArray()), ["error"] = j.Error,
            });
        var past = new JsonArray();
        foreach (var r in _manager.History.All.OrderByDescending(r => r.Finished).Take(10))
            past.Add(new JsonObject { ["file"] = r.FileName, ["result"] = r.State, ["checked"] = r.Verification, ["finished"] = r.Finished.ToString("o") });
        return new JsonObject { ["transfers"] = now, ["history"] = past };
    }

    // ---- the approval strip: VeraXfer's own controls, outside the page ---------------------------------------------------
    // One start at a time. Run counts only once this window has been the one in front for ArmDelay (a key or
    // click meant for something else can't land on it); Esc or 60 s is Not now.

    /// <summary>How long the window must have been in front before Run counts.</summary>
    private static readonly TimeSpan ArmDelay = TimeSpan.FromSeconds(1.5);

    private sealed record Waiting(AgentAction Action, TaskCompletionSource<bool> Answer);
    private readonly Queue<Waiting> _waitingOk = new();
    private Waiting? _showing;
    private DateTime _showingAt;
    private DateTime? _frontSince;
    private bool _armed;
    private Panel? _strip;
    private Label? _stripText;
    private Button? _stripRun, _stripNo;
    private readonly System.Windows.Forms.Timer _stripTick = new() { Interval = 250 };

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetForegroundWindow();

    private Task<bool> ApproveAsync(AgentAction action, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || IsDisposed) return Task.FromResult(false);
        var w = new Waiting(action, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || w.Answer.Task.IsCompleted) { w.Answer.TrySetResult(false); return; }
                _waitingOk.Enqueue(w);
                if (_showing == null) NextApproval();
            });
        }
        catch (InvalidOperationException) { return Task.FromResult(false); }
        if (ct.CanBeCanceled)
        {
            /* the caller gave up (Ask closing): no, and off the strip if it is showing */
            var stop = ct.Register(() => { if (w.Answer.TrySetResult(false)) OnWindow(() => { if (_showing == w) Answer(false); }); });
            _ = w.Answer.Task.ContinueWith(_ => stop.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return w.Answer.Task;
    }

    private void NextApproval()
    {
        /* one given up on while it waited is skipped */
        while (_waitingOk.Count > 0 && _waitingOk.Peek().Answer.Task.IsCompleted) _waitingOk.Dequeue();
        if (_waitingOk.Count == 0)
        {
            _showing = null;
            _stripTick.Stop();
            if (_strip != null) _strip.Visible = false;
            if (_view != null) { _view.BottomInset = 0; _view.Resize(); }
            return;
        }
        _showing = _waitingOk.Dequeue();
        _showingAt = DateTime.UtcNow;
        _frontSince = null;
        _armed = false;
        if (_strip == null) MakeStrip();
        _stripText!.Text = _showing.Action.What + (_waitingOk.Count > 0 ? $"  ({_waitingOk.Count} more after this)" : "");
        _stripRun!.Enabled = false;
        _strip!.Visible = true;
        _strip.BringToFront();
        if (_view != null) { _view.BottomInset = _strip.Height; _view.Resize(); }
        _stripNo!.Focus();
        _stripTick.Start();
        AskLog.Write("asking before " + _showing.Action.Tool);
    }

    private void Answer(bool yes)
    {
        var w = _showing;
        if (w == null) return;
        if (yes && !_armed) return;
        _showing = null;
        _stripTick.Stop();
        AskLog.Write(w.Action.Tool + (yes ? " allowed" : " not now"));
        w.Answer.TrySetResult(yes);
        NextApproval();
    }

    private void MakeStrip()
    {
        int Px(int v) => LogicalToDeviceUnits(v);
        _strip = new Panel { Dock = DockStyle.Bottom, Height = Px(110), BackColor = Theme.Surface, Visible = false, Padding = new Padding(Px(16), Px(10), Px(16), Px(10)) };
        _strip.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, 0, 0, _strip.Width, 0); };
        var head = new Label { Text = "Ask wants to:", ForeColor = Theme.Muted, AutoSize = true, Dock = DockStyle.Top };
        _stripText = new Label { ForeColor = Theme.Text, AutoSize = false, Dock = DockStyle.Fill, AutoEllipsis = true, Padding = new Padding(0, Px(4), 0, 0) };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = Px(40), FlowDirection = FlowDirection.RightToLeft, BackColor = Theme.Surface, WrapContents = false };
        _stripNo = Ui.Button("Not now", width: 100);
        _stripRun = Ui.Button("Run", primary: true, width: 100);
        _stripNo.Click += (_, _) => Answer(false);
        /* checked in Answer too: a disabled button can still be pressed through Windows' automation */
        _stripRun.Click += (_, _) => Answer(true);
        buttons.Controls.AddRange(new Control[] { _stripNo, _stripRun });
        _strip.Controls.Add(_stripText);
        _strip.Controls.Add(head);
        _strip.Controls.Add(buttons);
        Controls.Add(_strip);
        _stripTick.Tick += (_, _) =>
        {
            var front = IsHandleCreated && GetForegroundWindow() == Handle;
            _frontSince = front ? _frontSince ?? DateTime.UtcNow : null;
            _armed = _frontSince is { } since && DateTime.UtcNow - since >= ArmDelay;
            if (_stripRun.Enabled != _armed) _stripRun.Enabled = _armed;
            /* nobody answered: no */
            if ((DateTime.UtcNow - _showingAt).TotalSeconds >= 60) Answer(false);
        };
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && _showing != null) { Answer(false); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
