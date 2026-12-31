using System.Net;
using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Pi;

/// <summary>The program itself, in a folder of its own that is gone afterwards. No network, no server, nothing of yours.</summary>
internal static class SelfTest
{
    public static async Task<int> RunAsync(Out o, CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("veraxfer-pi-").FullName;
        Environment.SetEnvironmentVariable("VERAXFER_PI_STATE", Path.Combine(dir, "state"));
        State.Open();
        var bad = 0;
        async Task Try(string what, Func<Task> work)
        {
            string? why = null;
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { why = ex.Message; bad++; }
            o.Line(new { @event = "step", step = what, ok = why == null, why });
        }
        static void Must(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
        var quiet = new Meter(new Out(TextWriter.Null));
        var there = Directory.CreateDirectory(Path.Combine(dir, "there")).FullName;
        var file = Path.Combine(dir, "backup-2026-01-02.bin");
        try
        {
            var data = RandomNumberGenerator.GetBytes(3_000_001);
            await File.WriteAllBytesAsync(file, data, ct).ConfigureAwait(false);
            var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            await Try("SHA-256 of a known text", () =>
            {
                Must(Convert.ToHexString(SHA256.HashData("abc"u8)) == "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", "wrong SHA-256");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            await Try("send, check, then the real name", async () =>
            {
                await using var t = There.Local(there, quiet);
                await t.OpenAsync(0, ct).ConfigureAwait(false);
                var s = new Sender(t, quiet, o, new SentLog(t.PlaceKey), "x");
                using var local = LocalFile.Open(file);
                Must(await s.SendAsync(local, RemotePath.Combine(there, "copy.bin"), "copy.bin", ct).ConfigureAwait(false) == (How.Checked, sha), "not checked");
                Must((await File.ReadAllBytesAsync(Path.Combine(there, "copy.bin"), ct).ConfigureAwait(false)).AsSpan().SequenceEqual(data), "not the same bytes");
                Must((await s.SendAsync(local, RemotePath.Combine(there, "copy.bin"), "copy.bin", ct).ConfigureAwait(false)).How == How.WasThere, "sent twice");
                Must(Directory.GetFiles(there).Length == 1, "something was left behind");
            }).ConfigureAwait(false);
            await Try("one damaged byte is noticed", async () =>
            {
                var b = (byte[])data.Clone();
                b[1_234_567] ^= 1;
                var other = Path.Combine(dir, "damaged.bin");
                await File.WriteAllBytesAsync(other, b, ct).ConfigureAwait(false);
                Must(await Sender.HashAsync(other, quiet, "", "", ct).ConfigureAwait(false) != sha, "not noticed");
            }).ConfigureAwait(false);
            await Try("old copies: 7 daily and 1 per month", () =>
            {
                var from = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Local);
                var all = Enumerable.Range(0, 100).Select(i => new Sent($"/{i}", $"{i}", "x", 1, "", from.AddDays(-i).ToUniversalTime(), null)).ToList();
                var gone = OldCopies.ToDelete(all, new Keep { Daily = 7, PerMonth = 1 }).Select(s => s.Name).ToHashSet();
                /* 24 to 30 December, and the last ones of November, October and September. */
                Must(all.Where(s => !gone.Contains(s.Name)).Select(s => s.Name).SequenceEqual(["0", "1", "2", "3", "4", "5", "6", "30", "60", "91"]), "the wrong ones");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            await Try("fetch, a cut in the middle, and on from there", async () =>
            {
                var web = new Pretend(data);
                var to = Path.Combine(dir, "fetched.bin");
                var job = new Job { Url = "https://example.invalid/f", Path = to, Sha256 = sha };
                using var f = new Fetcher(quiet, new Out(TextWriter.Null), null, null, web);
                var cut = await Assert(() => f.FetchAsync(job, ct)).ConfigureAwait(false);
                Must(cut.Code == "connection-lost" && !File.Exists(to), "the cut wasn't noticed");
                Must((await f.FetchAsync(job, ct).ConfigureAwait(false)).Sha256 == sha && web.Started == web.CutAt, "it didn't go on");
                var wrong = await Assert(() => f.FetchAsync(job with { Path = to + "2", Sha256 = new string('0', 64) }, ct)).ConfigureAwait(false);
                Must(wrong.Code == "mismatch" && Directory.GetFiles(dir, "fetched.bin2*").Length == 0, "a wrong file stayed");
            }).ConfigureAwait(false);
            await Try("a Windows share must prove who it is", () => { SmbTarget.SignAlways(new SMBLibrary.Client.SMB2Client()); return Task.CompletedTask; }).ConfigureAwait(false);
            await Try("a link, or a pipe, isn't sent as a file", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                var link = Path.Combine(dir, "link");
                File.CreateSymbolicLink(link, file);
                Must((await Assert(() => Task.FromResult(LocalFile.Open(link, exactly: true))).ConfigureAwait(false)).Code == "changed", "the link was followed");
                Must(Posix.Look(file, false) is { IsFile: true, Mine: true, Names: 1 } && Posix.Look("/dev/null", false) is { IsFile: false }, "it can't tell a file from a device");
            }).ConfigureAwait(false);
            await Try("a secret never shows", () =>
            {
                using var w = new StringWriter();
                var hiding = new Out(w);
                hiding.Hide("pa\"ss-word");
                hiding.Line(new { say = "it was pa\"ss-word" });
                Must(!w.ToString().Contains("ss-word", StringComparison.Ordinal), "it showed");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            await Try("what it remembers is private", () =>
            {
                Must(OperatingSystem.IsWindows() || File.GetUnixFileMode(State.Folder) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "others can open it");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        finally
        {
            /* One by one, and a folder only once it is empty: nothing in VeraXfer deletes a whole tree. */
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.Delete(f);
            foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(dir)) Directory.Delete(d);
        }
        return bad == 0 ? Jobs.Result(o, "ok", "The program works on this machine. This says nothing about your network or your servers: use test for those.", new { version = Program.Version })
            : Jobs.Result(o, "failed", $"{(bad == 1 ? "1 check" : $"{bad} checks")} failed. Don't use this copy of the program.", new { version = Program.Version });
    }

    private static async Task<Fail> Assert<T>(Func<Task<T>> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Fail f) { return f; }
        throw new InvalidOperationException("it should have failed");
    }

    /// <summary>A web server that isn't one: the first answer breaks off in the middle.</summary>
    private sealed class Pretend(byte[] data) : HttpMessageHandler
    {
        public readonly int CutAt = data.Length / 3;
        public long Started = -1;
        private int _asked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var from = (int)(r.Headers.Range?.Ranges.First().From ?? 0);
            var first = _asked++ == 0;
            if (_asked == 2) Started = from;
            var resp = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(data, from, (first ? CutAt : data.Length) - from)),
            };
            resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"1\"");
            resp.Content.Headers.ContentLength = data.Length - from;
            if (from > 0) resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, data.Length - 1, data.Length);
            return Task.FromResult(resp);
        }
    }
}
