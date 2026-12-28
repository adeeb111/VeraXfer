using Veraxfer.App.Controls;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.App;

/// <summary>
/// Several servers open at once, one tab each, and a filter box over each list. Each tab keeps its own
/// connection, folder and listing; switching tabs doesn't reconnect.
/// </summary>
internal sealed partial class ExplorerView
{
    private const int MaxTabs = 8;

    private sealed class ServerTab
    {
        public DestinationProfile? Profile;
        public IDeliveryTarget? Target;
        public DestinationCapabilities? Caps;
        /// <summary>Why it couldn't connect, until it is tried again.</summary>
        public string? Problem;
        public string Folder = "";
        /// <summary>The folder its listing is of; null while it has never been listed.</summary>
        public string? Shown;
        public IReadOnlyList<RemoteEntry> Items = Array.Empty<RemoteEntry>();
    }

    private readonly List<ServerTab> _tabs = new() { new ServerTab() };
    private int _tab;
    private readonly ServerTabStrip _tabStrip = new() { Dock = DockStyle.Top };
    private readonly TextField _localFilter = new() { PlaceholderText = "Filter", AccessibleName = "Filter this PC's folder" };
    private readonly TextField _remoteFilter = new() { PlaceholderText = "Filter", AccessibleName = "Filter the server folder" };
    private readonly ToolTip _filterTips = new();

    private void SetUpTabsAndFilters()
    {
        _localFilter.TextChanged += (_, _) => RenderLocal();
        _remoteFilter.TextChanged += (_, _) => RenderRemote();
        _filterTips.SetToolTip(_localFilter, "Words or patterns like *.iso. Folders always show.");
        _filterTips.SetToolTip(_remoteFilter, "Words or patterns like *.iso. Folders always show.");
        _tabStrip.TabClicked += (_, i) => SwitchTab(i);
        _tabStrip.CloseClicked += async (_, i) => await CloseTabAsync(i);
        _tabStrip.NewClicked += (_, _) => NewTab();
        RenderTabs();
    }

    /* Connections an operation is using right now (upload, download, listing, compare, sync, edit, folder size):
       closing a tab or reconnecting waits for them to finish before the connection is closed under them. */
    private readonly Dictionary<IDeliveryTarget, int> _inUse = new();

    private sealed class Lease(Action done) : IDisposable { public void Dispose() => done(); }

    private IDisposable InUse(IDeliveryTarget t)
    {
        _inUse[t] = _inUse.GetValueOrDefault(t) + 1;
        return new Lease(() => { if (_inUse.TryGetValue(t, out var n)) { if (n <= 1) _inUse.Remove(t); else _inUse[t] = n - 1; } });
    }

    /// <summary>Closes a connection once nothing uses it any more (10 minutes at most).</summary>
    private async Task DisposeWhenFreeAsync(IDeliveryTarget t)
    {
        for (var i = 0; i < 1200 && _inUse.ContainsKey(t); i++) await Task.Delay(500);
        await t.DisposeAsync();
    }

    /// <summary>Writes what's on screen into the open tab.</summary>
    private void SaveTab()
    {
        var t = _tabs[_tab];
        t.Target = _target;
        t.Profile = _profile ?? t.Profile;
        t.Folder = _remoteShown ?? _remotePath.Text;
        t.Shown = _remoteShown;
        t.Items = _remoteItems;
    }

    /// <summary>Puts a tab's server, folder and listing on screen, and its server in quick connect.</summary>
    private void LoadTab(ServerTab t)
    {
        _target = t.Target;
        _profile = t.Profile;
        _remotePath.Text = t.Folder;
        _remoteShown = t.Shown;
        _remoteItems = t.Items;
        _remoteName.Text = t.Profile?.Name ?? "Server";
        FillQuickConnect(t.Profile);
        RenderRemote();
        /* Connected while another tab was open: its folder is read now, or it would stand there empty. */
        if (_target != null && _remoteShown == null) _ = LoadRemoteAsync(RemoteFolder);
    }

    private void SwitchTab(int index)
    {
        if (index == _tab || index < 0 || index >= _tabs.Count) return;
        SaveTab();
        _tab = index;
        LoadTab(_tabs[index]);
        _status.Text = _target == null ? "Type a server above and press Enter, or pick one from Saved." : $"{_profile?.Name} · {RemoteFolder}";
        RenderTabs();
    }

    private void NewTab()
    {
        if (_tabs.Count >= MaxTabs) { _status.Text = $"At most {MaxTabs} servers open at once."; return; }
        SaveTab();
        _tabs.Add(new ServerTab());
        _tab = _tabs.Count - 1;
        LoadTab(_tabs[_tab]);
        RenderTabs();
        _qcHost.Focus();
    }

    private async Task CloseTabAsync(int index)
    {
        /* A second click on a cross that is already gone, or a stale index, does nothing. */
        if (index < 0 || index >= _tabs.Count) return;
        /* Whichever tab closes, the open one's folder and listing are kept first. */
        SaveTab();
        var t = _tabs[index];
        /* Out of the list and off the screen first, then closed: nothing can use it while it closes. */
        _tabs.RemoveAt(index);
        if (_tabs.Count == 0) _tabs.Add(new ServerTab());
        var next = Math.Min(index == _tab ? index : (index < _tab ? _tab - 1 : _tab), _tabs.Count - 1);
        /* Load the chosen tab's state directly: the closed one is gone, so nothing is saved first. */
        _tab = next;
        LoadTab(_tabs[next]);
        RenderTabs();
        if (t.Target != null) await DisposeWhenFreeAsync(t.Target);
    }

    /// <summary>Called after connecting or changing folder so the tab's name follows.</summary>
    private void RenderTabs()
    {
        SaveTab();
        _tabStrip.SetTabs(_tabs.Select(t => (t.Profile != null ? t.Profile.Name : "New tab", t.Profile?.Protocol == DeliveryProtocol.RemotePc ? "your PC" : t.Profile?.Host ?? "", t.Target != null)).ToList(), _tab);
        var open = _tabs[_tab];
        _tabStrip.Info = open.Target != null && open.Profile is { } p
            ? (p.Protocol == DeliveryProtocol.RemotePc ? "Your PC" : p.Protocol == DeliveryProtocol.Share ? "Network share or folder" : $"{p.Protocol.ToString().ToUpperInvariant()} · {p.Host}:{p.Port}{(p.ViaPc == null ? "" : $" via {p.ViaPcName}")}") + (open.Caps?.Security is { Length: > 0 } sec ? $" · {sec}" : "")
              + (open.Caps?.HostKeyFingerprint is { Length: > 0 } ? " · host key checked" : "")
            : "";
        _qcGo.Text = _target != null ? "Reconnect" : "Connect";
        _qcGo.Invalidate();
    }

    // ---- folder size, only when asked ----------------------------------------------------------

    private async Task LocalFolderSizeAsync(DirectoryInfo d)
    {
        _status.Text = $"Counting {d.Name}…";
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var total = await Task.Run(() => FolderSize.Local(d.FullName, cts.Token), cts.Token);
            _status.Text = Describe(d.Name, total);
        }
        catch (OperationCanceledException) { _status.Text = $"{d.Name}: still counting after 2 minutes, stopped."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = ex.Message; }
    }

    private async Task RemoteFolderSizeAsync(RemoteEntry d)
    {
        if (_target is not { } target) return;
        using var use = InUse(target);
        _status.Text = $"Counting {d.Name}…";
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { _status.Text = Describe(d.Name, await FolderSize.RemoteAsync(target, d.FullPath, cts.Token)); }
        catch (OperationCanceledException) { _status.Text = $"{d.Name}: still counting after 2 minutes, stopped."; }
        /* Any server error (SSH, FTP, network) is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private static string Describe(string name, FolderTotal t) =>
        $"{name}: {(t.Partial ? "at least " : "")}{TransferRow.Format(t.Bytes)} in {t.Files:N0} files, {t.Folders:N0} folders";
}
