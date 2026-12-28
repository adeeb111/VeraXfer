using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>What the security review before 1.0 found.</summary>
public sealed class ReleaseSecurityTests
{
    private static AppGate Gate()
    {
        var g = new AppGate("act");
        g.ToApp("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        g.FromApp("""{"jsonrpc":"2.0","id":1,"result":{"tools":[{"name":"flush","annotations":{"readOnlyHint":false}}]}}""");
        return g;
    }

    private static string Call(string arguments) =>
        """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"flush","arguments":""" + arguments + "}}";

    [Fact]
    public void Everything_a_change_would_do_is_shown_or_it_is_refused()
    {
        var end = Gate().ToApp(Call("{\"a\":\"" + new string('x', 1000) + "\",\"last\":\"delete\"}"));
        Assert.Equal(GateVerdict.Ask, end.Verdict);
        Assert.Contains("delete", end.Held!.Arguments);
        var tooLong = Gate().ToApp(Call("{\"a\":\"" + new string('x', AppGate.MostShown) + "\"}"));
        Assert.Equal(GateVerdict.Refuse, tooLong.Verdict);
        Assert.Contains("too long", tooLong.Reply);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"flush","Name":"other","arguments":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"ping","Method":"tools/call","params":{"name":"flush"}}""")]
    public void A_key_twice_in_other_case_is_refused(string line) =>
        Assert.Equal(GateVerdict.Refuse, Gate().ToApp(line).Verdict);

    private static JsonObject Abilities()
    {
        var list = new JsonArray();
        foreach (var t in AgentDesk.Tools)
        {
            var act = t.Needs == AgentLevel.Act;
            list.Add(new JsonObject { ["id"] = t.Name, ["level"] = act ? "P2" : "P0", ["execution"] = new JsonObject { ["approval"] = act ? "yes_card" : "none" } });
        }
        list.Add(new JsonObject { ["id"] = "ask", ["level"] = "P0", ["execution"] = new JsonObject { ["approval"] = "none" } });
        return new JsonObject { ["capabilities"] = list };
    }

    private static JsonObject The(JsonObject abilities, string id) =>
        abilities["capabilities"]!.AsArray().Select(a => a!.AsObject()).Single(a => a["id"]!.GetValue<string>() == id);

    [Fact]
    public void Abilities_that_fit_the_catalog_are_used() => Assert.Null(AgentCatalog.Wrong(Abilities().ToJsonString()));

    [Fact]
    public void An_act_passed_off_as_a_look_is_never_used()
    {
        var level = Abilities();
        The(level, "send")["level"] = "P0";
        Assert.Contains("'send'", AgentCatalog.Wrong(level.ToJsonString()));
        var noCard = Abilities();
        The(noCard, "download")["execution"]!["approval"] = "none";
        Assert.Contains("'download'", AgentCatalog.Wrong(noCard.ToJsonString()));
        var strange = Abilities();
        The(strange, "ask")["id"] = "format_disk";
        Assert.Contains("'format_disk'", AgentCatalog.Wrong(strange.ToJsonString()));
        Assert.NotNull(AgentCatalog.Wrong("{}"));
        Assert.NotNull(AgentCatalog.Wrong("not json"));
        Assert.NotNull(AgentCatalog.Wrong(null));
    }
}
