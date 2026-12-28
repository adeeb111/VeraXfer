using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Flows;

/// <summary>What one step does. A fixed list on purpose: no step runs a program or a script on this PC.</summary>
public enum FlowKind { Files, GitHubRelease, GitHubBuild, Download, Check, Extract, Zip, Checksums, Approval, Deliver, Website, GitHubPublish, PublicCheck }

/// <summary>RemoteFolder: a folder on the server. Like the server itself, never taken from somebody else's flow.</summary>
public enum FieldKind { Line, Lines, Folder, PathOrFolder, Servers, Server, YesNo, RemoteFolder }

/// <summary>One setting of a step: its key in the file, its label on screen, a short hint.</summary>
public sealed record FlowField(string Key, string Label, string Hint = "", FieldKind Kind = FieldKind.Line, bool Needed = false);

/// <summary>A kind of step as people see it, and whether it changes something outside this PC.</summary>
public sealed record FlowBlock(FlowKind Kind, string Name, string Group, string Does, bool Outward, params FlowField[] Fields);

public sealed class FlowStep
{
    public string Id { get; set; } = NewId();
    public FlowKind Kind { get; set; }
    /// <summary>Off: skipped, but kept in the flow.</summary>
    public bool On { get; set; } = true;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> With { get; set; } = new(StringComparer.Ordinal);

    [JsonIgnore] public FlowBlock Block => FlowBlocks.For(Kind);
    public string Get(string key) => With.TryGetValue(key, out var v) ? v.Trim() : "";
    public bool Yes(string key) => Get(key) == "yes";
    public static string NewId() => Guid.NewGuid().ToString("N")[..8];
}

/// <summary>A flow: steps run from top to bottom, each one handing its files to the next.</summary>
public sealed class FlowPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>Look at the public addresses again 5 minutes, 1 hour and 24 hours after a run, while VeraXfer is open.</summary>
    public bool Recheck { get; set; }
    public List<FlowStep> Steps { get; set; } = new();

    public const int MaxSteps = 40;

    /// <summary>{version} appears somewhere, so a run has to be told which version it is (unless a GitHub release says so).</summary>
    [JsonIgnore]
    public bool NeedsVersion =>
        !Steps.Any(s => s.On && s.Kind == FlowKind.GitHubRelease)
        && Steps.Any(s => s.On && s.With.Values.Any(v => v.Contains("{version}", StringComparison.Ordinal) || v.Contains("{tag}", StringComparison.Ordinal)));

    public FlowPlan Copy() => System.Text.Json.JsonSerializer.Deserialize<FlowPlan>(System.Text.Json.JsonSerializer.Serialize(this, JsonFile.Options), JsonFile.Options)!;

    /// <summary>What is wrong with it, in words, before anything runs. Empty: it can run.</summary>
    public List<string> Problems(Func<string, DestinationProfile?> server)
    {
        var bad = new List<string>();
        if (Name.Trim().Length is 0 or > 80 || Name.Any(char.IsControl)) bad.Add("Give the flow a name.");
        var on = Steps.Where(s => s.On).ToList();
        if (on.Count == 0) { bad.Add("Add at least one step."); return bad; }
        if (Steps.Count > MaxSteps) bad.Add($"A flow has at most {MaxSteps} steps.");
        if (Steps.GroupBy(s => s.Id).Any(g => g.Count() > 1)) bad.Add("Two steps share an id.");
        var haveFiles = false;
        for (var i = 0; i < on.Count; i++)
        {
            var s = on[i];
            var at = $"{Steps.IndexOf(s) + 1}. {s.Block.Name}: ";
            foreach (var f in s.Block.Fields)
            {
                var v = s.Get(f.Key);
                if (f.Needed && v.Length == 0) bad.Add(at + $"fill in {f.Label}.");
                if (v.Any(c => char.IsControl(c) && !(f.Kind == FieldKind.Lines && c is '\n' or '\r' or '\t'))) bad.Add(at + $"{f.Label} holds a control character.");
                if (f.Kind is FieldKind.Servers or FieldKind.Server)
                    foreach (var name in Split(v))
                        if (server(name) == null) bad.Add(at + $"there is no server called {name}.");
            }
            if (s.Kind is FlowKind.Check or FlowKind.Extract or FlowKind.Zip or FlowKind.Checksums or FlowKind.Deliver or FlowKind.GitHubPublish && !haveFiles)
                bad.Add(at + "no step before it brings any files.");
            if (s.Kind is FlowKind.Files or FlowKind.GitHubRelease or FlowKind.GitHubBuild or FlowKind.Download) haveFiles = true;
            switch (s.Kind)
            {
                case FlowKind.GitHubRelease or FlowKind.GitHubBuild or FlowKind.GitHubPublish
                    when s.Get("repo").Length > 0 && !GitHubReleases.TryParse(s.Get("repo"), out _, out _, out _, out _):
                    bad.Add(at + "the repository is written owner/name.");
                    break;
                case FlowKind.Download:
                    if (s.Get("url").Length > 0 && !IsWeb(Fill(s.Get("url"), "1", "1"))) bad.Add(at + "the address must start with https:// or http://.");
                    if (s.Get("sha256").Length > 0 && !Sha256Text.TryParse(s.Get("sha256"), out _)) bad.Add(at + "the SHA-256 is 64 hex characters.");
                    break;
                case FlowKind.Zip or FlowKind.Checksums when s.Get("name").Length > 0 && LocalNames.Problem(Fill(s.Get("name"), "1", "1")) is { } p:
                    bad.Add(at + p);
                    break;
                /* Without a folder it publishes what an unzip or a build unpacked; plain files give it nothing. */
                case FlowKind.Website when s.Get("folder").Length == 0 && !on.Take(i).Any(b => b.Kind is FlowKind.Extract or FlowKind.GitHubBuild):
                    bad.Add(at + "choose the website's folder, or put an Unzip step before it.");
                    break;
                case FlowKind.PublicCheck:
                    foreach (var u in Lines(s.Get("files")).Concat(Lines(s.Get("pages")).Select(l => PageRule(l).Url)))
                        if (!IsWeb(Fill(u, "1", "1"))) bad.Add(at + $"not a web address: {u}");
                    if (s.Get("files").Length == 0 && s.Get("pages").Length == 0 && !on.Take(i).Any(b => b.Kind == FlowKind.GitHubPublish && !b.Yes("draft")))
                        bad.Add(at + "add an address to check.");
                    break;
            }
        }
        return bad.Distinct().ToList();
    }

    private static bool IsWeb(string t) => Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && u.UserInfo.Length == 0;

    public static string Fill(string text, string version, string tag) =>
        text.Replace("{version}", version, StringComparison.Ordinal).Replace("{tag}", tag, StringComparison.Ordinal);

    public static List<string> Split(string list) =>
        list.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>"https://site/page | words the page must show" (the words are optional).</summary>
    public static (string Url, string? Must) PageRule(string line)
    {
        var bar = line.IndexOf('|', StringComparison.Ordinal);
        return bar < 0 ? (line.Trim(), null) : (line[..bar].Trim(), line[(bar + 1)..].Trim() is { Length: > 0 } t ? t : null);
    }

    /// <summary>"*.exe; *.zip" against a file name; empty means every file.</summary>
    public static bool Matches(string patterns, string name)
    {
        var list = Split(patterns);
        return list.Count == 0 || list.Any(p => Wild(p, name));
    }

    /// <summary>A server got another name: the steps that send to it go by the new one. True when one did.</summary>
    public bool ServerRenamed(string from, string to)
    {
        var any = false;
        foreach (var s in Steps)
            foreach (var key in new[] { "servers", "server" })
            {
                var names = Split(s.Get(key));
                var at = names.FindIndex(n => string.Equals(n, from, StringComparison.OrdinalIgnoreCase));
                if (at < 0) continue;
                names[at] = to;
                s.With[key] = string.Join("; ", names);
                any = true;
            }
        return any;
    }

    /// <summary>* and ? only. Linear matching, so no pattern can make it slow.</summary>
    public static bool Wild(string pattern, string text) =>
        System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, text, ignoreCase: true);
}

public static class FlowBlocks
{
    private static readonly FlowField Which = new("files", "Which files", "*.exe; *.zip   (empty: all)");

    public static readonly IReadOnlyList<FlowBlock> All = new FlowBlock[]
    {
        new(FlowKind.Files, "Files on this PC", "Get", "Takes a file, or every file in a folder.", false,
            new FlowField("path", "File or folder", "", FieldKind.PathOrFolder, true), Which),
        new(FlowKind.GitHubRelease, "GitHub release", "Get", "Downloads a release's files and checks each SHA-256.", false,
            new FlowField("repo", "Repository", "owner/name", Needed: true), new FlowField("tag", "Tag", "empty: the latest"), Which),
        new(FlowKind.GitHubBuild, "GitHub build", "Get", "Takes the newest build of a branch, only if it passed. Needs a GitHub token.", false,
            new FlowField("repo", "Repository", "owner/name", Needed: true), new FlowField("branch", "Branch", "main", Needed: true),
            new FlowField("workflow", "Workflow file", "ci.yml", Needed: true), new FlowField("artifact", "Artifact", "*   (empty: all)"),
            new FlowField("checks", "Must have passed", "build; CodeQL   (empty: every workflow)")),
        new(FlowKind.Download, "Web address", "Get", "Downloads one file.", false,
            new FlowField("url", "Address", "https://…", Needed: true), new FlowField("sha256", "Expected SHA-256", "empty: looks for one next to the file"),
            new FlowField("must", "Stop without a SHA-256", "", FieldKind.YesNo)),
        new(FlowKind.Check, "Check files", "Prepare", "Stops the flow if something is missing or not signed.", false,
            new FlowField("need", "Files that must be there", "App.exe; *.zip"), new FlowField("signer", "Signed by", "a name in the signature"), Which),
        new(FlowKind.Extract, "Unzip", "Prepare", "Unpacks zip files. The contents join the flow's files.", false, Which),
        new(FlowKind.Zip, "Make a zip", "Prepare", "Puts files into one zip.", false,
            new FlowField("name", "Zip name", "App-{version}.zip", Needed: true), Which),
        new(FlowKind.Checksums, "SHA-256 list", "Prepare", "Writes a SHA256SUMS file.", false,
            new FlowField("name", "File name", "SHA256SUMS", Needed: true), Which),
        new(FlowKind.Approval, "Ask me", "Decide", "Waits for your yes. The files can't change after it.", false,
            new FlowField("note", "What to look at", "optional")),
        new(FlowKind.Deliver, "Send to servers", "Publish", "Sends, verifies and keeps the file it replaces.", true,
            new FlowField("servers", "Servers", "", FieldKind.Servers, true), new FlowField("folder", "Folder there", "empty: the server's own", FieldKind.RemoteFolder), Which),
        new(FlowKind.Website, "Publish a website", "Publish", "Sends only what changed. Old pages are kept on the server.", true,
            new FlowField("server", "Server", "", FieldKind.Server, true), new FlowField("folder", "Website folder on this PC", "empty: what was unzipped", FieldKind.Folder),
            new FlowField("to", "Folder there", "empty: the server's own", FieldKind.RemoteFolder), new FlowField("skip", "Never send", "drafts; *.psd"),
            new FlowField("remove", "Move away pages that are gone here", "", FieldKind.YesNo)),
        new(FlowKind.GitHubPublish, "Publish on GitHub", "Publish", "Makes a draft, uploads, checks every file, then publishes. Needs a GitHub token.", true,
            new FlowField("repo", "Repository", "owner/name", Needed: true), new FlowField("tag", "Tag", "v{version}", Needed: true),
            new FlowField("title", "Title", "empty: the tag"), new FlowField("notes", "Release notes", "", FieldKind.Lines),
            new FlowField("auto", "Let GitHub write the notes", "", FieldKind.YesNo), new FlowField("draft", "Leave it as a draft", "", FieldKind.YesNo), Which),
        new(FlowKind.PublicCheck, "Check what people get", "Prove", "Downloads the public files again and compares them.", false,
            new FlowField("files", "Download addresses", "one per line", FieldKind.Lines),
            new FlowField("pages", "Pages", "https://… | words it must show", FieldKind.Lines),
            new FlowField("wait", "Keep trying for (minutes)", "5")),
    };

    public static FlowBlock For(FlowKind kind) => All.First(b => b.Kind == kind);
}

/// <summary>Ready-made flows to start from.</summary>
public static class FlowTemplates
{
    private static FlowStep S(FlowKind kind, params (string Key, string Value)[] with)
    {
        var s = new FlowStep { Kind = kind };
        foreach (var (k, v) in with) s.With[k] = v;
        return s;
    }

    public static readonly IReadOnlyList<(string Name, string Does, Func<FlowPlan> Make)> All = new (string, string, Func<FlowPlan>)[]
    {
        ("Release an app", "GitHub build, check, publish, download it back", () => new FlowPlan
        {
            Name = "Release an app", Recheck = true,
            Steps =
            {
                S(FlowKind.GitHubBuild, ("branch", "main"), ("workflow", "ci.yml")), S(FlowKind.Check), S(FlowKind.Checksums, ("name", "SHA256SUMS")),
                S(FlowKind.Approval), S(FlowKind.GitHubPublish, ("tag", "v{version}"), ("auto", "yes")), S(FlowKind.PublicCheck, ("wait", "5")),
            },
        }),
        ("GitHub release to servers", "Latest release, verified, to your servers", () => new FlowPlan
        {
            Name = "GitHub release to servers",
            Steps = { S(FlowKind.GitHubRelease), S(FlowKind.Approval), S(FlowKind.Deliver) },
        }),
        ("Test first, then live", "The same files to a test server, then the live one", () => new FlowPlan
        {
            Name = "Test first, then live",
            Steps =
            {
                S(FlowKind.Files), S(FlowKind.Checksums, ("name", "SHA256SUMS")), S(FlowKind.Approval, ("note", "Send to the test server?")), S(FlowKind.Deliver),
                S(FlowKind.Approval, ("note", "The test server is fine. Go live?")), S(FlowKind.Deliver),
            },
        }),
        ("Publish a website", "Only the changed pages, then look at the live site", () => new FlowPlan
        {
            Name = "Publish a website", Recheck = true,
            Steps = { S(FlowKind.Approval), S(FlowKind.Website), S(FlowKind.PublicCheck, ("wait", "5")) },
        }),
        ("Download, check, send", "Checked here, sent, checked again on the server", () => new FlowPlan
        {
            Name = "Download, check, send",
            Steps = { S(FlowKind.Download, ("must", "yes")), S(FlowKind.Approval), S(FlowKind.Deliver) },
        }),
        ("Download, unzip, send", "A file from the web, unpacked, to a server", () => new FlowPlan
        {
            Name = "Download, unzip, send",
            Steps = { S(FlowKind.Download), S(FlowKind.Extract), S(FlowKind.Approval), S(FlowKind.Deliver) },
        }),
        ("Empty flow", "Start from nothing", () => new FlowPlan { Name = "New flow" }),
    };

    /// <summary>
    /// A finished transfer as a flow you can run again. A web address is taken without what was after the "?": signed
    /// links end, and their key must not land in a file.
    /// </summary>
    public static FlowPlan? FromTransfer(TransferRecord r)
    {
        var plan = new FlowPlan { Name = r.FileName.Length > 60 ? r.FileName[..60] : r.FileName };
        if (GitHubReleases.TryParse(r.Source, out var owner, out var repo, out var tag, out var asset) && tag != null && asset != null
            && r.Source.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
            /* The next release has another number in its name: the version part becomes a *. */
            plan.Steps.Add(S(FlowKind.GitHubRelease, ("repo", $"{owner}/{repo}"), ("files", Regex.Replace(asset, @"\d+(?:[._]\d+)+", "*", RegexOptions.None, TimeSpan.FromSeconds(1)))));
        else if (Uri.TryCreate(r.Source, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
        {
            var step = S(FlowKind.Download, ("url", TransferRecord.Redact(u)));
            /* The hash given by hand for that file goes along: the flow must not check less than the transfer did. */
            if (r is { HashSource: nameof(HashSource.UserPasted), State: nameof(Jobs.JobState.Completed), Sha256: { } given }) step.With["sha256"] = given;
            plan.Steps.Add(step);
        }
        else if (r.LocalPath != null && r.Deliveries.Count > 0) plan.Steps.Add(S(FlowKind.Files, ("path", r.LocalPath)));
        else return null;
        var servers = r.Deliveries.Select(d => d.Destination).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (servers.Count > 0)
        {
            plan.Steps.Add(S(FlowKind.Approval));
            plan.Steps.Add(S(FlowKind.Deliver, ("servers", string.Join("; ", servers))));
        }
        return plan;
    }
}
