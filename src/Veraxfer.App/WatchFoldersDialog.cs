using System.Drawing;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>Folders whose new files are delivered with a recipe. Files already in a folder are left alone.</summary>
internal sealed class WatchFoldersDialog : Form
{
    private readonly ListView _list = Ui.List(("Folder", 330), ("Recipe", 150), ("Passport", 80));
    private readonly ComboBox _recipe = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    private readonly CheckBox _passport = new() { Text = "Save a File Passport", AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(8, 8, 8, 0) };
    private readonly List<WatchFolder> _items;

    public WatchFoldersDialog(JobManager manager)
    {
        Text = "Watch folders";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 780, 420);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Surface);
        _list.CheckBoxes = true;
        _items = manager.Settings.WatchFolders.Select(w => new WatchFolder { Folder = w.Folder, Recipe = w.Recipe, Enabled = w.Enabled, Passport = w.Passport }).ToList();
        foreach (var r in manager.Settings.Recipes.Where(r => r.Destinations.Count > 0)) _recipe.Items.Add(r.Name);
        if (_recipe.Items.Count > 0) _recipe.SelectedIndex = 0;

        var note = Ui.Note("New files in these folders are sent to the recipe's servers once they stop changing. Subfolders and files already there are left alone. Tick to turn a folder on or off.");
        note.Dock = DockStyle.Top;
        var add = Ui.Button("Add folder…", width: 130, icon: Glyph.Folder);
        var remove = Ui.Button("Remove", width: 90);
        var save = Ui.Button("Save", primary: true, width: 90);
        add.Click += (_, _) =>
        {
            if (_recipe.SelectedItem is not string recipe) { MessageBox.Show(this, "Make a recipe with at least one server first (Servers › Recipes).", Text); return; }
            /* Nobody gives a SHA-256 with a file dropped in a folder, so that rule could never be kept here. */
            if (manager.FindRecipe(recipe)?.RequireSha256 == true) { MessageBox.Show(this, $"{recipe} delivers only what matches a SHA-256, and a file put in a folder comes without one. Choose another recipe.", Text); return; }
            using var pick = new FolderBrowserDialog { Description = "Folder to watch" };
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            if (_items.Any(i => string.Equals(Path.GetFullPath(i.Folder), Path.GetFullPath(pick.SelectedPath), StringComparison.OrdinalIgnoreCase)))
            { MessageBox.Show(this, "That folder is already watched.", Text); return; }
            _items.Add(new WatchFolder { Folder = pick.SelectedPath, Recipe = recipe, Passport = _passport.Checked });
            Fill();
        };
        remove.Click += (_, _) =>
        {
            foreach (var w in _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<WatchFolder>().ToList()) _items.Remove(w);
            Fill();
        };
        _list.ItemChecked += (_, e) => { if (e.Item.Tag is WatchFolder w) w.Enabled = e.Item.Checked; };
        save.Click += (_, _) =>
        {
            manager.Settings.WatchFolders = _items;
            manager.SaveSettings();
            DialogResult = DialogResult.OK;
        };

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 10, 0, 0), BackColor = Theme.Surface, WrapContents = false };
        bottom.FitsButtons();
        bottom.Controls.AddRange(new Control[] { _recipe, _passport, add, remove, save });
        Controls.Add(Ui.Card(_list));
        Controls.Add(note);
        Controls.Add(bottom);
        Fill();
    }

    private void Fill()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var w in _items)
            _list.Items.Add(new ListViewItem(new[] { w.Folder, w.Recipe, w.Passport ? "yes" : "" }) { Tag = w, Checked = w.Enabled });
        _list.EndUpdate();
    }
}
