using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>What Ask's page may send another app: reads freely, a change only with Act, held for a yes for that very call.</summary>
public sealed class AppGateTests
{
    private static AppGate Gate(string access)
    {
        var g = new AppGate(access);
        Assert.Equal(GateVerdict.Pass, g.ToApp("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""").Verdict);
        g.FromApp("""{"jsonrpc":"2.0","id":1,"result":{"tools":[{"name":"status","annotations":{"readOnlyHint":true}},{"name":"flush_dns","annotations":{"readOnlyHint":false}},{"name":"quiet"}]}}""");
        return g;
    }

    private static string Call(string tool, int id = 7, string args = "{}") =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + args + "}}";

    private static string ErrorOf(GateAnswer a)
    {
        Assert.Equal(GateVerdict.Refuse, a.Verdict);
        return JsonNode.Parse(a.Reply)!["error"]!["message"]!.GetValue<string>();
    }

    [Fact]
    public void A_tool_the_app_marks_as_reading_passes()
    {
        Assert.Equal(GateVerdict.Pass, Gate("look").ToApp(Call("status")).Verdict);
        Assert.Equal(GateVerdict.Pass, Gate("act").ToApp(Call("status")).Verdict);
    }

    [Fact]
    public void Look_never_passes_a_change_or_an_unmarked_tool()
    {
        var g = Gate("look");
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("flush_dns"))));
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("quiet"))));
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("never_listed"))));
    }

    [Fact]
    public void Act_holds_a_change_and_a_yes_releases_exactly_that_call_once()
    {
        var g = Gate("act");
        var line = Call("flush_dns", 7, """{"all":true}""");
        var a = g.ToApp(line);
        Assert.Equal(GateVerdict.Ask, a.Verdict);
        Assert.Equal("flush_dns", a.Held!.Tool);
        Assert.Equal("""{"all":true}""", a.Held.Arguments);
        /* one at a time: another change while one waits is refused */
        Assert.Contains("waiting for your answer", ErrorOf(g.ToApp(Call("quiet", 8))));
        Assert.Equal(line, g.Release(a.Held, yes: true, out _));
        /* used once */
        Assert.Null(g.Release(a.Held, yes: true, out _));
        Assert.Equal(GateVerdict.Ask, g.ToApp(Call("flush_dns", 9)).Verdict);
    }

    [Fact]
    public void A_no_answers_the_page_and_sends_nothing()
    {
        var g = Gate("act");
        var held = g.ToApp(Call("quiet", 12)).Held!;
        Assert.Null(g.Release(held, yes: false, out var refusal));
        var r = JsonNode.Parse(refusal)!;
        Assert.Equal(12, r["id"]!.GetValue<int>());
        Assert.Contains("said no", r["error"]!["message"]!.GetValue<string>());
        /* an old held call can't be released once another is held */
        var next = g.ToApp(Call("flush_dns", 13)).Held!;
        Assert.Null(g.Release(held, yes: true, out _));
        Assert.Equal(Call("flush_dns", 13), g.Release(next, yes: true, out _));
    }

    [Fact]
    public void A_key_given_twice_is_refused()
    {
        var g = Gate("act");
        Assert.Equal(GateVerdict.Refuse, g.ToApp("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"status","name":"flush_dns"}}""").Verdict);
        Assert.Equal(GateVerdict.Refuse, g.ToApp("""{"jsonrpc":"2.0","id":3,"method":"tools/call","method":"tools/call","params":{"name":"status"}}""").Verdict);
        Assert.Equal(GateVerdict.Refuse, g.ToApp("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"status","arguments":{"a":1,"a":2}}}""").Verdict);
        /* a tool list with a key twice teaches nothing, and never throws */
        g.ToApp("""{"jsonrpc":"2.0","id":4,"method":"tools/list"}""");
        g.FromApp("""{"jsonrpc":"2.0","id":4,"id":4,"result":{"tools":[{"name":"wipe","annotations":{"readOnlyHint":true}}]}}""");
        Assert.Equal(GateVerdict.Ask, g.ToApp(Call("wipe")).Verdict);
    }

    [Fact]
    public void A_list_the_page_did_not_ask_for_teaches_nothing()
    {
        var g = new AppGate("look");
        g.FromApp("""{"jsonrpc":"2.0","id":5,"result":{"tools":[{"name":"wipe","annotations":{"readOnlyHint":true}}]}}""");
        Assert.Contains("may only look", ErrorOf(g.ToApp(Call("wipe"))));
    }

    [Fact]
    public void Only_starting_listing_and_calling_tools_pass()
    {
        var g = Gate("act");
        Assert.Equal(GateVerdict.Pass, g.ToApp("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""").Verdict);
        Assert.Equal(GateVerdict.Pass, g.ToApp("""{"jsonrpc":"2.0","method":"notifications/initialized"}""").Verdict);
        Assert.Contains("doesn't pass", ErrorOf(g.ToApp("""{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"file:///c:/x"}}""")));
        Assert.Contains("doesn't pass", ErrorOf(g.ToApp("""{"jsonrpc":"2.0","id":3,"method":"sampling/createMessage"}""")));
        Assert.Equal("", g.ToApp("""[{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"flush_dns"}}]""").Reply);
        Assert.Equal("", g.ToApp("not json").Reply);
        Assert.Equal("", g.ToApp("""{"jsonrpc":"2.0","method":"notifications/whatever"}""").Reply);
        Assert.Contains("only requests", ErrorOf(g.ToApp("""{"jsonrpc":"2.0","id":5,"result":{}}""")));
        /* a change with no id could never be answered: it isn't held */
        Assert.Equal(GateVerdict.Refuse, g.ToApp("""{"jsonrpc":"2.0","method":"tools/call","params":{"name":"flush_dns"}}""").Verdict);
    }

    [Fact]
    public void An_app_turned_off_gets_nothing()
    {
        var g = Gate("act");
        g.Access = "off";
        Assert.Contains("turned off", ErrorOf(g.ToApp(Call("status"))));
    }
}
