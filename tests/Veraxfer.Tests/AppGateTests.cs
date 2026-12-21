using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>What Ask's page may send another app: reads freely, a change only with Act and a yes on VeraXfer's Run bar.</summary>
public sealed class AppGateTests
{
    private DateTime _now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private AppGate Gate(string access)
    {
        var g = new AppGate(access, () => _now);
        Assert.Null(g.ToApp("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        g.FromApp("""{"jsonrpc":"2.0","id":1,"result":{"tools":[{"name":"status","annotations":{"readOnlyHint":true}},{"name":"flush_dns","annotations":{"readOnlyHint":false}},{"name":"quiet"}]}}""");
        return g;
    }

    private static string Call(string tool, int id = 7) =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":{}}}";

    private static string ErrorOf(string? line) => JsonNode.Parse(line!)!["error"]!["message"]!.GetValue<string>();

    [Fact]
    public void A_tool_the_app_marks_as_reading_passes()
    {
        Assert.Null(Gate("look").ToApp(Call("status")));
        Assert.Null(Gate("act").ToApp(Call("status")));
    }

    [Fact]
    public void Look_never_passes_a_change_or_an_unmarked_tool()
    {
        var g = Gate("look");
        g.Yes();
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("flush_dns"))));
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("quiet"))));
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("never_listed"))));
    }

    [Fact]
    public void Act_passes_one_change_per_yes_within_a_minute()
    {
        var g = Gate("act");
        Assert.Contains("needs your yes", ErrorOf(g.ToApp(Call("flush_dns"))));
        g.Yes();
        Assert.Null(g.ToApp(Call("flush_dns")));
        Assert.Contains("needs your yes", ErrorOf(g.ToApp(Call("flush_dns", 8))));
        g.Yes();
        _now = _now.AddMinutes(2);
        Assert.Contains("needs your yes", ErrorOf(g.ToApp(Call("flush_dns", 9))));
    }

    [Fact]
    public void A_list_the_page_did_not_ask_for_teaches_nothing()
    {
        var g = new AppGate("look", () => _now);
        g.FromApp("""{"jsonrpc":"2.0","id":5,"result":{"tools":[{"name":"wipe","annotations":{"readOnlyHint":true}}]}}""");
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("wipe"))));
    }

    [Fact]
    public void Only_starting_listing_and_calling_tools_pass()
    {
        var g = Gate("act");
        Assert.Null(g.ToApp("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""));
        Assert.Null(g.ToApp("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Contains("doesn't pass", ErrorOf(g.ToApp("""{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"file:///c:/x"}}""")));
        Assert.Contains("doesn't pass", ErrorOf(g.ToApp("""{"jsonrpc":"2.0","id":3,"method":"sampling/createMessage"}""")));
        Assert.Equal("", g.ToApp("""[{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"flush_dns"}}]"""));
        Assert.Equal("", g.ToApp("not json"));
        Assert.Equal("", g.ToApp("""{"jsonrpc":"2.0","method":"notifications/whatever"}"""));
        Assert.Contains("only requests", ErrorOf(g.ToApp("""{"jsonrpc":"2.0","id":5,"result":{}}""")));
    }

    [Fact]
    public void An_app_turned_off_gets_nothing()
    {
        var g = Gate("act");
        g.Access = "off";
        Assert.Contains("turned off", ErrorOf(g.ToApp(Call("status"))));
    }
}
