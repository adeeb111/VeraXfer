using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.App.Controls;
using Veraxfer.Engine.Agents;

namespace Veraxfer.App.Ask;

/// <summary>
/// Adds a language model for Ask (MindBot's mindbot/models), or takes one away. The key is typed here, in VeraXfer, and kept
/// with the server passwords; the page never sees it. A cloud model needs its prices and a monthly budget first: MindBot
/// stops at nine tenths of it. Ask stays offline until a model is chosen in its list.
/// </summary>
internal sealed class AddModelDialog : FormDialog
{
    private sealed record Provider(string Id, string Name, bool Local, string? Base);
    private static readonly Provider[] Providers =
    {
        new("ollama", "Ollama (on this PC)", true, "http://127.0.0.1:11434"),
        new("lmstudio", "LM Studio or other (on this PC)", true, "http://127.0.0.1:1234"),
        new("anthropic", "Anthropic", false, null),
        new("openai", "OpenAI", false, null),
        new("google", "Google", false, null),
        new("openrouter", "OpenRouter", false, null),
    };
    /* MindBot's price table (src/sdk/models.ts), USD per million tokens; anything else is filled in */
    private static readonly (string Prefix, double In, double Out)[] Known =
        { ("claude-haiku-5-5", 0.1, 0.5), ("claude-sonnet-5-5", 2, 10), ("claude-opus-5-5", 4, 20) };

    private readonly ModelWire _wire;
    private readonly ComboBox _provider, _model;
    private readonly TextBox _base, _key, _priceIn, _priceOut, _budget;
    private readonly CheckBox _remember;
    private readonly Label _keyNote, _listNote;
    private readonly ListBox _have;
    private readonly Dictionary<string, (double In, double Out)> _offeredPrices = new(StringComparer.Ordinal);

    /// <summary>The model to add (MindBot's ModelEntry), when Save was pressed with one filled in.</summary>
    public JsonObject? Entry { get; private set; }
    /// <summary>Models to take away, by id.</summary>
    public List<string> Removed { get; } = new();

    public AddModelDialog(ModelWire wire, JsonArray? have) : base("Models for Ask", 620, 560)
    {
        _wire = wire;
        Ok.Text = "Save";
        Grid.Controls.Add(new Label { Text = "Ask works offline. A model answers what MindBot can't, once you pick it in Ask's list. A cloud model gets what you ask, and the parts of files Ask found for it.", AutoSize = true, MaximumSize = new Size(FieldWidth + LabelWidth, 0), ForeColor = Theme.Muted, BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 10) }, 0, 0);
        Grid.SetColumnSpan(Grid.Controls[^1], 2);
        _provider = Field("Where", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 400 });
        foreach (var p in Providers) _provider.Items.Add(p.Name);
        _base = Field("Address", new TextField { Width = 400, PlaceholderText = "http://127.0.0.1:11434" });
        _key = Field("Key", new TextField { Width = 400, UseSystemPasswordChar = true, PlaceholderText = "Paste the provider's API key" });
        _key.AccessibleName = "API key";
        _remember = Field("", new CheckBox { Text = "Remember on this PC (encrypted for your Windows account)", AutoSize = true, BackColor = Theme.Surface });
        _keyNote = Field("", new Label { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Surface });
        _model = Field("Model", new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 400 });
        var list = Ui.Button("List the models", width: 150);
        list.Margin = new Padding(0, 2, 0, 4);
        Field("", list);
        _listNote = Field("", new Label { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Surface });
        _priceIn = Field("Price in", new TextField { Width = 160, PlaceholderText = "USD per million tokens" });
        _priceOut = Field("Price out", new TextField { Width = 160, PlaceholderText = "USD per million tokens" });
        _budget = Field("Monthly budget", new TextField { Width = 160, PlaceholderText = "USD, e.g. 5" });
        _have = Field("Models you have", new ListBox { Height = 80, Width = 400, BorderStyle = BorderStyle.FixedSingle });
        foreach (var e in have ?? new JsonArray())
            if (e is JsonObject o && o["id"]?.GetValue<string>() is { } id) _have.Items.Add(id);
        var remove = Ui.Button("Remove", width: 100);
        remove.Click += (_, _) =>
        {
            if (_have.SelectedItem is not string id) return;
            Removed.Add(id);
            _have.Items.Remove(id);
            remove.Enabled = _have.SelectedIndex >= 0;
        };
        Field("", remove);
        _have.SelectedIndexChanged += (_, _) => remove.Enabled = _have.SelectedIndex >= 0;
        remove.Enabled = false;
        list.Click += async (_, _) => await ListAsync();
        _model.TextChanged += (_, _) => FillPrice();
        _provider.SelectedIndexChanged += (_, _) => Show(Providers[_provider.SelectedIndex]);
        _provider.SelectedIndex = 0;
    }

    private void Show(Provider p)
    {
        _base.Enabled = p.Local;
        _base.Text = p.Local ? p.Base! : "";
        _key.Enabled = !p.Local;
        _key.Text = "";
        _remember.Enabled = !p.Local;
        _remember.Checked = !p.Local && _wire.Saved(p.Id);
        _keyNote.Text = p.Local ? "Nothing leaves this PC." : _wire.Keys().Contains(p.Id) ? "A key is kept for " + ModelWire.Names[p.Id] + ". Leave this empty to keep it." : "Kept until VeraXfer closes, or on this PC if you tick Remember.";
        _priceIn.Enabled = _priceOut.Enabled = _budget.Enabled = !p.Local;
        _model.Items.Clear();
        _listNote.Text = "";
        _offeredPrices.Clear();
        /* Another provider has other prices: nothing filled in for the last one stays. */
        _priceIn.Text = _priceOut.Text = _filledIn = _filledOut = "";
        FillPrice();
    }

    /* The prices filled in here, to tell them from ones the person typed: those are never changed. */
    private string _filledIn = "", _filledOut = "";

    private async Task ListAsync()
    {
        var p = Providers[_provider.SelectedIndex];
        if (!p.Local && _key.Text.Trim().Length > 0 && _wire.SetKey(p.Id, _key.Text, _remember.Checked) is { } bad) { _listNote.Text = bad; return; }
        _listNote.Text = "Asking…";
        try
        {
            var text = await _wire.CallAsync(p.Id, p.Local ? _base.Text.Trim() : null, "models", null, CancellationToken.None);
            using var d = JsonDocument.Parse(text);
            _model.Items.Clear();
            _offeredPrices.Clear();
            if (d.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var m in data.EnumerateArray().Take(500))
                {
                    if (!m.TryGetProperty("id", out var idEl) || idEl.GetString() is not { Length: > 0 and < 200 } id) continue;
                    id = id.StartsWith("models/", StringComparison.Ordinal) ? id["models/".Length..] : id;
                    _model.Items.Add(id);
                    if (m.TryGetProperty("pricing", out var pr) && pr.ValueKind == JsonValueKind.Object
                        && double.TryParse(pr.TryGetProperty("prompt", out var a) ? a.GetString() : null, NumberStyles.Float, CultureInfo.InvariantCulture, out var pin)
                        && double.TryParse(pr.TryGetProperty("completion", out var b) ? b.GetString() : null, NumberStyles.Float, CultureInfo.InvariantCulture, out var pout))
                        _offeredPrices[id] = (pin * 1e6, pout * 1e6);
                }
            _listNote.Text = _model.Items.Count == 0 ? "It listed no models." : $"{_model.Items.Count} models. Pick one.";
            if (_model.Items.Count > 0 && _model.Text.Length == 0) _model.SelectedIndex = 0;
        }
        catch (Exception ex) when (ex is ModelWireException or JsonException or HttpRequestException)
        {
            _listNote.Text = "Couldn't list them: " + ex.Message;
        }
    }

    private void FillPrice()
    {
        var m = _model.Text.Trim();
        (double In, double Out)? price = _offeredPrices.TryGetValue(m, out var o) ? o : null;
        foreach (var k in Known) if (price == null && m.StartsWith(k.Prefix, StringComparison.Ordinal)) price = (k.In, k.Out);
        if (_priceIn.Text != _filledIn || _priceOut.Text != _filledOut) return;
        /* A model with no known price empties them: the last model's price must never stand for this one. */
        var known = price != null && !Providers[_provider.SelectedIndex].Local;
        _priceIn.Text = _filledIn = known ? price!.Value.In.ToString("0.####", CultureInfo.InvariantCulture) : "";
        _priceOut.Text = _filledOut = known ? price!.Value.Out.ToString("0.####", CultureInfo.InvariantCulture) : "";
    }

    protected override bool Validate(out string message)
    {
        message = "";
        var p = Providers[_provider.SelectedIndex];
        var model = _model.Text.Trim();
        if (model.Length == 0) { Entry = null; return Removed.Count > 0 || Fail("Choose a model, or Cancel.", out message); }
        if (model.Length > 200 || model.Any(char.IsControl)) return Fail("That isn't a model name.", out message);
        var entry = new JsonObject { ["id"] = p.Id + ":" + model, ["provider"] = p.Id, ["model"] = model };
        if (p.Local)
        {
            var b = _base.Text.Trim().TrimEnd('/');
            if (ModelWire.Address(p.Id, b, "models") == null) return Fail("A model on this PC has an address like http://127.0.0.1:11434.", out message);
            entry["base"] = b;
        }
        else
        {
            static bool Num(string s, out double v) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0 && v < 100000;
            if (!Num(_priceIn.Text, out var pin) || !Num(_priceOut.Text, out var pout)) return Fail("Fill in what it costs (USD per million tokens), so it can stay inside your budget.", out message);
            if (!Num(_budget.Text, out var budget)) return Fail("Set a monthly budget in USD.", out message);
            if (_key.Text.Trim().Length > 0 && _wire.SetKey(p.Id, _key.Text, _remember.Checked) is { } bad) return Fail(bad, out message);
            if (!_wire.Keys().Contains(p.Id)) return Fail("Paste the key for " + ModelWire.Names[p.Id] + ".", out message);
            if (_key.Text.Trim().Length == 0 && _remember.Checked != _wire.Saved(p.Id)) _wire.Remember(p.Id, _remember.Checked);
            entry["priceIn"] = pin;
            entry["priceOut"] = pout;
            entry["budget"] = budget;
        }
        Entry = entry;
        return true;
    }

    private static bool Fail(string text, out string message)
    {
        message = text;
        return false;
    }
}
