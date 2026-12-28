using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Engine.Flows;

/// <summary>
/// The release passport: where the files came from, what was done to them, who said yes, where they went and what people
/// get. Signed like a File Passport, so veraxfer verify-receipt checks it.
/// </summary>
public static class FlowReport
{
    private static string At(DateTime t) => t.ToString("o", CultureInfo.InvariantCulture);

    public static string Json(FlowRun run)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            lock (run)
            {
                var files = run.Files.ToList();
                w.WriteStartObject();
                w.WriteString("Kind", "Flow");
                w.WriteString("FileName", run.Plan.Name + (run.Tag.Length > 0 ? " " + run.Tag : ""));
                /* One hash for the whole set, so verify-receipt has one to show: the SHA-256 of the sorted list below. */
                w.WriteString("Sha256", SetHash(files));
                w.WriteString("Result", run.Summary);
                if (run.Tag.Length > 0) w.WriteString("Version", run.Tag);
                if (run.Repo != null) w.WriteString("Repository", run.Repo);
                if (run.Commit != null) w.WriteString("Commit", run.Commit);
                if (run.BuildUrl != null) w.WriteString("Source", run.BuildUrl);
                w.WriteString("Started", At(run.Started));
                if (run.Finished is { } end) w.WriteString("Finished", At(end));
                if (run.RolledBackAt is { } undone) w.WriteString("RolledBackAt", At(undone));
                w.WriteStartArray("Files");
                foreach (var f in files)
                {
                    w.WriteStartObject();
                    w.WriteString("Name", f.Name);
                    w.WriteString("Sha256", f.Sha256);
                    w.WriteNumber("Size", f.Size);
                    w.WriteString("From", f.From);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("Steps");
                foreach (var s in run.Plan.Steps)
                {
                    var r = run.For(s);
                    w.WriteStartObject();
                    w.WriteString("Step", s.Block.Name);
                    w.WriteString("Result", r.Word);
                    w.WriteString("Note", r.Note);
                    if (r.ApprovedBy != null) w.WriteString("ApprovedBy", r.ApprovedBy);
                    if (r.Finished is { } f) w.WriteString("Finished", At(f));
                    if (r.ReleaseUrl != null) w.WriteString("Release", r.ReleaseUrl);
                    if (r.Deliveries.Count > 0)
                    {
                        w.WriteStartArray("Deliveries");
                        foreach (var d in r.Deliveries)
                        {
                            w.WriteStartObject();
                            w.WriteString("Server", d.Server);
                            w.WriteString("File", d.File);
                            w.WriteString("Path", d.RemotePath);
                            w.WriteString("Result", d.RolledBack ? "Rolled back" : d.MovedAway ? "Moved away" : d.AlreadyThere ? "Already there" : d.Ok ? "Delivered" : d.MaybePlaced ? "Not confirmed" : "Failed");
                            w.WriteString("Check", d.Check);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("Checks");
                foreach (var h in run.Health)
                {
                    w.WriteStartObject();
                    w.WriteString("At", At(h.At));
                    w.WriteStartArray("Lines");
                    foreach (var l in h.Lines) w.WriteStringValue($"{(l.Ok switch { true => "Good", false => "Bad", _ => "Can't tell" })}: {l.What}: {l.Note}");
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SetHash(IEnumerable<FlowFile> files) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Concat(files.OrderBy(f => f.Name, StringComparer.Ordinal).ThenBy(f => f.Sha256, StringComparer.Ordinal).Select(f => $"{f.Sha256}  {f.Name}\n"))))).ToLowerInvariant();

    public static string Html(FlowRun run, string signedJson)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        var title = run.Plan.Name + (run.Tag.Length > 0 ? " " + run.Tag : "");
        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>").Append(E(title)).Append("</title>")
          .Append("<style>body{font-family:Segoe UI,system-ui,sans-serif;color:#0F172A;background:#F3F5FA;margin:0;padding:32px}main{max-width:980px;margin:auto;background:#fff;border:1px solid #E4E7F0;border-radius:12px;padding:28px}")
          .Append("h1{font-size:22px;margin:0 0 4px}h2{font-size:15px;margin:26px 0 4px}.m{color:#64748B}table{width:100%;border-collapse:collapse;font-size:14px}th{text-align:left;color:#64748B;font-weight:600;border-bottom:1px solid #E4E7F0;padding:8px}")
          .Append("td{padding:8px;border-bottom:1px solid #F1F3F8;vertical-align:top}.ok{color:#15803D}.bad{color:#B91C1C}code{font-size:12px;word-break:break-all}</style></head><body><main>")
          .Append("<h1>").Append(E(title)).Append("</h1><p class=\"m\">").Append(E(run.Summary)).Append(" · ").Append(E(run.Started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
          .Append(run.Commit != null ? $" · {E(run.Repo)}, commit <code>{E(run.Commit)}</code>" : "").Append("</p>");
        lock (run)
        {
            sb.Append("<h2>Steps</h2><table>");
            foreach (var s in run.Plan.Steps)
            {
                var r = run.For(s);
                sb.Append("<tr><td>").Append(E(s.Block.Name)).Append("</td><td class=\"").Append(r.IsUndone ? "m" : r.State == StepState.Done ? "ok" : r.State == StepState.Failed ? "bad" : "m").Append("\">")
                  .Append(E(r.Word)).Append("</td><td>").Append(E(r.Note)).Append("</td></tr>");
            }
            sb.Append("</table><h2>Files</h2><table>");
            foreach (var f in run.Files.Take(500))
                sb.Append("<tr><td>").Append(E(f.Name)).Append("</td><td><code>").Append(E(f.Sha256)).Append("</code></td><td class=\"m\">").Append(E(f.From)).Append("</td></tr>");
            if (run.Files.Count() > 500) sb.Append("<tr><td colspan=\"3\" class=\"m\">The rest are in the signed data.</td></tr>");
            sb.Append("</table>");
            if (run.LatestHealth is { } h)
            {
                sb.Append("<h2>What people get, ").Append(E(h.At.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))).Append("</h2><table>");
                foreach (var l in h.Lines)
                    sb.Append("<tr><td>").Append(E(l.What)).Append("</td><td class=\"").Append(l.Ok switch { true => "ok", false => "bad", _ => "m" }).Append("\">").Append(E(l.Note)).Append("</td></tr>");
                sb.Append("</table>");
            }
        }
        /* The encoder writes < as \u003C, so nothing in the data can end the script element. */
        sb.Append("<p class=\"m\">Signed on this PC. Check it with <code>veraxfer verify-receipt</code>.</p><script type=\"application/json\" id=\"vx-receipt\">")
          .Append(signedJson.Replace("</", "<\\/", StringComparison.Ordinal)).Append("</script></main></body></html>");
        return sb.ToString();
    }
}
