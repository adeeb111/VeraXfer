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
        public string Folder = "";
        public IReadOnlyList<RemoteEntry> Items = Array.Empty<RemoteEntry>();
    }

    private readonly List<ServerTab> _tabs = new() { new ServerTab() };
    private int _tab;
    private readonly FlowLayoutPanel _tabStrip = new() { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 4) };
    /* One tooltip for the tab strip, reused: a new one per redraw would pile up. */
    private readonly ToolTip _tabTips = new();
    private readonly TextBox _localFilter = new() { Width = 130, PlaceholderText = "Filter" };
    private readonly TextBox _remoteFilter = new() { Width = 130, PlaceholderText = "Filter" };

    private void SetUpTabsAndFilters(FlowLayoutPanel remoteTop)
    {
        _localFilter.TextChanged += (_, _) => RenderLocal();
        _remoteFilter.TextChanged += (_, _) => RenderRemote();
        new ToolTip().SetToolTip(_localFilter, "Words or patterns like *.iso. Folders always show.");
        new ToolTip().SetToolTip(_remoteFilter, "Words or patterns like *.iso. Folders always show.");
        _localPath.Parent?.Controls.Add(_localFilter);
        remoteTop.Controls.Add(_remoteFilter);
        remoteTop.Parent?.Controls.Add(_tabStrip);
        RenderTabs();
    }

    /// <summary>Writes what's on screen into the open tab.</summary>
    private void SaveTab()
    {
        var t = _tabs[_tab];
        t.Target = _target;
        t.Profile = _target == null ? t.Profile : _server.SelectedItem as DestinationProfile;
        t.Folder = _remotePath.Text;
        t.Items = _remoteItems;
    }

    private void SwitchTab(int index)
    {
        if (index == _tab || index < 0 || index >= _tabs.Count) return;
        SaveTab();
        _tab = index;
        var t = _tabs[index];
        _target = t.Target;
        if (t.Profile != null && _server.Items.Contains(t.Profile)) _server.SelectedItem = t.Profile;
        _remotePath.Text = t.Folder;
        _remoteItems = t.Items;
        RenderRemote();
        _status.Text = t.Target == null ? "Choose a server and click Open." : $"{t.Profile?.Name} · {t.Folder}";
        RenderTabs();
    }

    private void NewTab()
    {
        if (_tabs.Count >= MaxTabs) { _status.Text = $"At most {MaxTabs} servers open at once."; return; }
        SaveTab();
        _tabs.Add(new ServerTab());
        _tab = _tabs.Count - 2;
        SwitchTab(_tabs.Count - 1);
    }

    private async Task CloseTabAsync(int index)
    {
        /* Whichever tab closes, the open one's folder and listing are kept first. */
        SaveTab();
        var t = _tabs[index];
        if (t.Target != null) await t.Target.DisposeAsync();
        _tabs.RemoveAt(index);
        if (_tabs.Count == 0) _tabs.Add(new ServerTab());
        var next = Math.Min(index == _tab ? index : (index < _tab ? _tab - 1 : _tab), _tabs.Count - 1);
        /* Load the chosen tab's state directly: the closed one is gone, so nothing is saved first. */
        _tab = next;
        var n = _tabs[next];
        _target = n.Target;
        if (n.Profile != null && _server.Items.Contains(n.Profile)) _server.SelectedItem = n.Profile;
        _remotePath.Text = n.Folder;
        _remoteItems = n.Items;
        RenderRemote();
        RenderTabs();
    }

    /// <summary>Called after connecting or changing folder so the tab's name follows.</summary>
    private void RenderTabs()
    {
        SaveTab();
        _tabStrip.SuspendLayout();
        foreach (Control c in _tabStrip.Controls.Cast<Control>().ToList()) { _tabStrip.Controls.Remove(c); c.Dispose(); }
        for (var i = 0; i < _tabs.Count; i++)
        {
            var index = i;
            var t = _tabs[i];
            var name = t.Target != null && t.Profile != null ? t.Profile.Name : "New tab";
            var tab = Ui.Button(name, primary: i == _tab, width: 90, icon: t.Target != null ? Glyph.Globe : null);
            tab.Click += (_, _) => SwitchTab(index);
            tab.MouseUp += async (_, e) => { if (e.Button == MouseButtons.Middle) await CloseTabAsync(index); };
            _tabTips.SetToolTip(tab, t.Target != null ? $"{name} · {t.Folder}\nMiddle-click to close" : "Middle-click to close");
            _tabStrip.Controls.Add(tab);
        }
        var add = Ui.Button("", width: 36, icon: Glyph.Add);
        _tabTips.SetToolTip(add, "Open another server");
        add.Click += (_, _) => NewTab();
        _tabStrip.Controls.Add(add);
        if (_tabs.Count > 1)
        {
            var close = Ui.Button("", width: 36, icon: Glyph.Cancel);
            _tabTips.SetToolTip(close, "Close this tab");
            close.Click += async (_, _) => await CloseTabAsync(_tab);
            _tabStrip.Controls.Add(close);
        }
        _tabStrip.ResumeLayout();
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
        if (_target == null) return;
        _status.Text = $"Counting {d.Name}…";
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { _status.Text = Describe(d.Name, await FolderSize.RemoteAsync(_target, d.FullPath, cts.Token)); }
        catch (OperationCanceledException) { _status.Text = $"{d.Name}: still counting after 2 minutes, stopped."; }
        /* Any server error (SSH, FTP, network) is shown, like the folder listing does. */
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private static string Describe(string name, FolderTotal t) =>
        $"{name}: {(t.Partial ? "at least " : "")}{TransferRow.Format(t.Bytes)} in {t.Files:N0} files, {t.Folders:N0} folders";
}
