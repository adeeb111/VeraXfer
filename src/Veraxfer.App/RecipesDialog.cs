using Veraxfer.App.Controls;
using System.Drawing;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>The saved recipes: add, edit, remove.</summary>
internal sealed class RecipesDialog : Form
{
    private readonly JobManager _manager;
    private readonly Action _enable;
    private readonly ListView _list = Ui.List(("Name", 150), ("Save to", 200), ("SHA-256", 90), ("Deliver to", 200), ("Backup", 110));

    public RecipesDialog(JobManager manager)
    {
        _manager = manager;
        Text = "Recipes";
        Font = Theme.Body;
        BackColor = Theme.Background;
        StartPosition = FormStartPosition.CenterParent;
        Ui.SizeTo(this, 780, 420);
        MinimizeBox = false;
        Padding = new Padding(16);
        Theme.ApplyChrome(this, Theme.Background);

        var add = Ui.Button("Add recipe", primary: true, width: 120);
        var edit = Ui.Button("Edit", width: 90);
        var remove = Ui.Button("Remove", width: 90);
        add.Click += (_, _) => Edit(null);
        edit.Click += (_, _) => { if (Selected() is { } r) Edit(r); };
        _list.DoubleClick += (_, _) => { if (Selected() is { } r) Edit(r); };
        remove.Click += (_, _) =>
        {
            if (Selected() is not { } r) return;
            /* A watched folder without its recipe delivers nothing any more: said before it goes. */
            var folders = _manager.Settings.WatchFolders.Where(w => string.Equals(w.Recipe, r.Name, StringComparison.OrdinalIgnoreCase)).Select(w => w.Folder).ToList();
            var used = folders.Count == 0 ? "" : $"\n\nWatched folders that use it will stop delivering:\n{string.Join("\n", folders)}";
            if (MessageBox.Show(this, $"Remove the recipe {r.Name}?" + used, "Remove recipe", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _manager.Settings.Recipes.Remove(r);
            if (string.Equals(_manager.Settings.BrowserRecipe, r.Name, StringComparison.OrdinalIgnoreCase)) _manager.Settings.BrowserRecipe = null;
            foreach (var key in _manager.Settings.CategoryRecipes.Where(kv => string.Equals(kv.Value, r.Name, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
                _manager.Settings.CategoryRecipes.Remove(key);
            _manager.SaveSettings();
            Reload();
        };
        var export = Ui.Button("Export…", width: 90, icon: Glyph.Upload);
        var import = Ui.Button("Import…", width: 90, icon: Glyph.Import);
        Ui.Tip(export, "Save the selected recipe (or all) with the servers they use. No passwords or keys are included.");
        _enable = Ui.OnSelection(_list, edit, remove);
        export.Click += (_, _) => Export();
        import.Click += (_, _) => Import();
        var buttons = Ui.Row();
        buttons.Dock = DockStyle.Top;
        buttons.Controls.AddRange(new Control[] { add, edit, remove, export, import });
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        top.Controls.Add(Ui.Note("A recipe is a saved way to handle a download: where it goes on this PC, whether it must match a SHA-256, and which servers get it. Pick one when adding a download, for browser downloads (Settings), or as recipe in an imported list."));
        top.Controls.Add(buttons);
        Controls.Add(Ui.Card(_list));
        Controls.Add(top);
        Reload();
    }

    private Recipe? Selected() => _list.SelectedItems.Count == 0 ? null : _list.SelectedItems[0].Tag as Recipe;

    private void Reload()
    {
        _list.Items.Clear();
        foreach (var r in _manager.Settings.Recipes)
            _list.Items.Add(new ListViewItem(new[]
            {
                r.Name, string.IsNullOrWhiteSpace(r.Folder) ? "(as chosen)" : r.Folder!, r.RequireSha256 ? "Required" : "If found",
                r.Destinations.Count == 0 ? "-" : string.Join(", ", r.Destinations),
                r.KeepBackup switch { true => "Always", false => "Never", _ => "Server's setting" },
            }) { Tag = r });
        _enable();
    }

    private void Export()
    {
        var chosen = Selected() is { } one ? new List<Recipe> { one } : _manager.Settings.Recipes.ToList();
        if (chosen.Count == 0) return;
        using var save = new SaveFileDialog
        {
            FileName = chosen.Count == 1 ? $"{chosen[0].Name}.vxrecipes" : "VeraXfer recipes.vxrecipes",
            Filter = "VeraXfer recipes (*.vxrecipes)|*.vxrecipes",
        };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(save.FileName, RecipeBundle.Export(_manager.Settings, chosen)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Could not save: {ex.Message}", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void Import()
    {
        using var open = new OpenFileDialog { Filter = "VeraXfer recipes (*.vxrecipes)|*.vxrecipes", Title = "Import recipes" };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (new FileInfo(open.FileName).Length > RecipeBundle.MaxBytes) throw new InvalidDataException("The file is too large to be a recipe file.");
            var notes = new List<string>();
            var (recipes, servers) = RecipeBundle.Import(_manager.Settings, File.ReadAllText(open.FileName), notes);
            _manager.SaveSettings();
            Reload();
            var text = $"Added {recipes} recipe{(recipes == 1 ? "" : "s")} and {servers} server{(servers == 1 ? "" : "s")}."
                       + (servers > 0 ? " Each server asks for its password and confirms its key the first time." : "")
                       + (notes.Count > 0 ? "\n\n" + string.Join("\n", notes.Take(12)) : "");
            MessageBox.Show(this, text, "Import recipes");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageBox.Show(this, $"Could not import: {ex.Message}", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void Edit(Recipe? existing)
    {
        using var dlg = new RecipeDialog(_manager, existing);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (existing == null) _manager.Settings.Recipes.Add(dlg.Recipe);
        _manager.SaveSettings();
        Reload();
    }
}

/// <summary>One recipe's fields.</summary>
internal sealed class RecipeDialog : FormDialog
{
    private readonly JobManager _manager;
    private readonly Recipe? _existing;
    private readonly TextBox _name, _folder;
    private readonly CheckBox _requireHash;
    private readonly CheckedListBox _deliver;
    private readonly ComboBox _backup;
    private readonly CheckedListBox _defaultFor;

    public Recipe Recipe { get; private set; } = new();

    public RecipeDialog(JobManager manager, Recipe? existing) : base(existing == null ? "Add recipe" : "Edit recipe", 600, 520)
    {
        _manager = manager;
        _existing = existing;
        _name = Field("Name", new TextField { Text = existing?.Name ?? "", PlaceholderText = "e.g. Router images" });
        _folder = FolderField("Save to", existing?.Folder ?? "");
        _folder.PlaceholderText = "Empty: the folder chosen when adding";
        _requireHash = Field("", new CheckBox { Text = "Deliver only if it matches a SHA-256", Checked = existing?.RequireSha256 ?? false, AutoSize = true });
        Ui.Tip(_requireHash, "Paste the SHA-256 or import a list. One from the same site as the file doesn't count.");
        _deliver = Field("Deliver to", new CheckedListBox { Height = 110, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle });
        foreach (var d in manager.Settings.Destinations)
            _deliver.Items.Add(d.Name, existing?.Destinations.Contains(d.Name, StringComparer.OrdinalIgnoreCase) == true);
        _backup = Field("Back up replaced files", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 });
        _backup.Items.AddRange(new object[] { "Each server's own setting", "Always", "Never" });
        _backup.SelectedIndex = existing?.KeepBackup switch { true => 1, false => 2, _ => 0 };
        _defaultFor = Field("Use by default for", new CheckedListBox { Height = 96, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle });
        foreach (var c in Enum.GetNames<Veraxfer.Engine.Download.FileCategory>())
            _defaultFor.Items.Add(c, existing != null && manager.Settings.CategoryRecipes.TryGetValue(c, out var n) && string.Equals(n, existing.Name, StringComparison.OrdinalIgnoreCase));
        Ui.Tip(_defaultFor, "New downloads of these kinds use this recipe when none is picked.");
    }

    protected override bool Validate(out string message)
    {
        message = "";
        var name = _name.Text.Trim();
        if (name.Length == 0) { message = "Give the recipe a name."; return false; }
        if (name.Length > 60 || name.Any(char.IsControl)) { message = "Use a shorter name, without control characters."; return false; }
        if (_manager.Settings.Recipes.Any(r => !ReferenceEquals(r, _existing) && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            message = "A recipe with that name already exists.";
            return false;
        }
        var folder = _folder.Text.Trim();
        if (folder.Length > 0 && !Directory.Exists(folder)) { message = "That folder does not exist."; return false; }
        var r = _existing ?? new Recipe();
        var oldName = r.Name;
        r.Name = name;
        r.Folder = folder.Length > 0 ? folder : null;
        r.RequireSha256 = _requireHash.Checked;
        r.Destinations = _deliver.CheckedItems.Cast<string>().ToList();
        r.KeepBackup = _backup.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        /* Category defaults: ticked ones point here; unticked ones that pointed here (by old or new name) are cleared. */
        foreach (var c in Enum.GetNames<Veraxfer.Engine.Download.FileCategory>())
        {
            var ticked = _defaultFor.CheckedItems.Cast<string>().Contains(c);
            var current = _manager.Settings.CategoryRecipes.GetValueOrDefault(c);
            if (ticked) _manager.Settings.CategoryRecipes[c] = name;
            else if (current != null && (string.Equals(current, oldName, StringComparison.OrdinalIgnoreCase) || string.Equals(current, name, StringComparison.OrdinalIgnoreCase)))
                _manager.Settings.CategoryRecipes.Remove(c);
        }
        /* Renaming keeps the browser choice pointing at it. */
        if (_existing != null && string.Equals(_manager.Settings.BrowserRecipe, oldName, StringComparison.OrdinalIgnoreCase))
            _manager.Settings.BrowserRecipe = name;
        /* And so do the watch folders that use it. */
        if (_existing != null)
            foreach (var w in _manager.Settings.WatchFolders.Where(w => string.Equals(w.Recipe, oldName, StringComparison.OrdinalIgnoreCase))) w.Recipe = name;
        Recipe = r;
        return true;
    }
}
