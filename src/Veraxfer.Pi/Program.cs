using System.Reflection;
using System.Runtime.InteropServices;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Pi;

internal static class Program
{
    private const string Help = """
        veraxfer-pi: moves one file or folder, checks it, and ends.

          veraxfer-pi send       to SFTP, a Windows share, WebDAV or S3
          veraxfer-pi fetch      over https, also from a private GitHub release
          veraxfer-pi check      a file against a SHA-256, here or at the other end
          veraxfer-pi test       a place to send to: reach, sign in, write, check, delete, free space
          veraxfer-pi forget-key the remembered key of an SFTP server
          veraxfer-pi selftest   this program itself, without a network
          veraxfer-pi version

        The job is JSON on stdin, or in a file only you can open: veraxfer-pi send /path/to/job.json
        It answers with one JSON line at a time. Stop it with Ctrl+C or SIGTERM. All of it is in README.md.
        """;

    public static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static async Task<int> Main(string[] args)
    {
        var command = args.Length > 0 ? args[0] : "help";
        if (command is "help" or "--help" or "-h") { Console.WriteLine(Help); return 0; }
        if (command is "version" or "--version") { Console.WriteLine(Version); return 0; }
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false));
        var o = new Out(stdout);
        using var stop = new CancellationTokenSource();
        void Stop(PosixSignalContext c) { c.Cancel = true; try { stop.Cancel(); } catch (ObjectDisposedException) { } }
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
        try
        {
            Posix.StepBack();
            if (command == "selftest") return await SelfTest.RunAsync(o, stop.Token).ConfigureAwait(false);
            if (command is not ("send" or "fetch" or "check" or "test" or "forget-key")) throw new Fail("bad-job", "There is no such command. See veraxfer-pi help.");
            if (args.Length > 2) throw new Fail("bad-job", "Only the job's file may follow the command. A password or key never goes on the command line.");
            var job = Job.Parse(args.Length == 2 && args[1] != "-" ? FromFile(args[1]) : await Task.Run(Console.In.ReadToEnd).WaitAsync(stop.Token).ConfigureAwait(false));
            State.Open();
            var meter = new Meter(o);
            return command switch
            {
                "send" => await Jobs.SendAsync(job, meter, o, stop.Token).ConfigureAwait(false),
                "fetch" => await Jobs.FetchAsync(job, meter, o, stop.Token).ConfigureAwait(false),
                "check" => await Jobs.CheckAsync(job, meter, o, stop.Token).ConfigureAwait(false),
                "test" => await Jobs.TestAsync(job, meter, o, stop.Token).ConfigureAwait(false),
                _ => Jobs.ForgetKey(job, o),
            };
        }
        catch (Exception) when (stop.IsCancellationRequested) { return Jobs.Result(o, "cancelled", "Stopped. Start the same job again to go on."); }
        catch (Exception ex)
        {
            var f = Fail.From(ex, "The other side", connected: true);
            /* For whoever looks into it: the other side's or a library's own words. Not for a person, and never to be obeyed. */
            var detail = f.Code is "failed" or "server-error" && f.InnerException is { } why ? RemotePath.Printable(why.Message) : null;
            return Jobs.Result(o, f.Code, f.Message, new { detail = detail?.Length > 200 ? detail[..200] : detail });
        }
    }

    private static string FromFile(string path) => LocalFile.PrivateText(Path.GetFullPath(path), "job");
}

/// <summary>The commands. Each ends with exactly one "result" line and the exit code that goes with it.</summary>
internal static class Jobs
{
    private const int MostFiles = 50_000;

    /// <summary>"done" is said only for what was checked.</summary>
    public static int Result(Out o, string code, string say, object? more = null)
    {
        var line = new Dictionary<string, object?>
        {
            ["event"] = "result", ["ok"] = code == "ok", ["state"] = code switch { "ok" => "done", "unchecked" => "unchecked", "cancelled" => "cancelled", _ => "failed" }, ["code"] = code, ["say"] = say,
        };
        if (more != null) foreach (var p in more.GetType().GetProperties()) if (p.GetValue(more) is { } v) line[p.Name] = v;
        o.Line(line);
        return Fail.Codes[code];
    }

    public static async Task<int> SendAsync(Job job, Meter meter, Out o, CancellationToken ct)
    {
        Only(job, "send", job.To != null, job is { At: null, Name: null, Url: null, Github: null, Token: null, TokenFile: null, Sha256: null });
        var path = job.FilePath.TrimEnd('/');
        var isFolder = Directory.Exists(path);
        if (!isFolder && !File.Exists(path)) throw new Fail("not-found", "The file to send isn't there.");
        if (isFolder && job.Keep != null) throw new Fail("bad-job", "\"keep\" works for one file, not for a folder.");
        if (job.Keep is { } k && (k.Daily < 0 || k.PerMonth < 0 || k.Months is < 1 || k.Daily + k.PerMonth < 1)) throw new Fail("bad-job", "\"keep\" must keep at least one copy.");
        var name = Path.GetFileName(path);
        /* Which files are copies of the same thing is for the caller to say. A guess could delete the wrong ones. */
        if (job.Keep != null && string.IsNullOrWhiteSpace(job.Set)) throw new Fail("bad-job", "\"keep\" needs a \"set\": one name for all the copies of the same thing, such as buddy-backup.");
        var set = job.Set ?? "";
        if (set.Any(char.IsControl)) throw new Fail("bad-job", "\"set\" can't be used.");

        List<(string Local, string[] Parts, long Size)> files = new();
        var skipped = 0;
        if (isFolder)
        {
            var walk = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };
            void Walk(string at, string[] parts)
            {
                foreach (var i in new DirectoryInfo(at).EnumerateFileSystemInfos("*", walk).OrderBy(i => i.Name, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    /* A link could lead anywhere on the Pi; a pipe or a device has no end. */
                    if (i.LinkTarget != null || i is FileInfo && OperatingSystem.IsLinux() && Posix.Look(i.FullName, false) is not { IsFile: true }) { skipped++; continue; }
                    if (i is DirectoryInfo) Walk(i.FullName, [.. parts, i.Name]);
                    else files.Add((i.FullName, [.. parts, i.Name], ((FileInfo)i).Length));
                    if (files.Count > MostFiles) throw new Fail("bad-job", $"More than {MostFiles} files are too many for one job.");
                }
            }
            Walk(File.ResolveLinkTarget(path, true)?.FullName ?? path, [name]);
            if (files.Count == 0) throw new Fail("not-found", "There is no file in that folder.");
            if (job.To!.Type == "smb" && files.GroupBy(f => string.Join('/', f.Parts), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } same)
                throw new Fail("bad-job", $"On a Windows share {string.Join(" and ", same.Take(2).Select(f => string.Join('/', f.Parts)))} would be one file. Rename one of them.");
        }
        else using (var one = LocalFile.Open(path)) files.Add((path, [name], one.Size));

        await using var there = There.At(job.To!, job.LimitMbps, meter, o);
        using var held = State.Lock(there.PlaceKey);
        await there.Line.ReachAsync(ct).ConfigureAwait(false);
        var log = new SentLog(there.PlaceKey) { Many = isFolder };
        var sender = new Sender(there, meter, o, log, set, job.Overwrite);
        try
        {
            return await there.Line.WatchAsync(async live =>
            {
                meter.Begin("connecting", name, -1);
                var caps = await there.OpenAsync(files.Max(f => f.Size), live).ConfigureAwait(false);
                if (there.NewKey) o.Line(new { @event = "new-key", key = caps.HostKeyFingerprint, say = $"{there.Who} is new. Its key is remembered from now on." });
                await sender.SweepAsync(live).ConfigureAwait(false);
                var made = new HashSet<string>(StringComparer.Ordinal);
                int sent = 0, was = 0;
                List<string> unchecked_ = new();
                var sha = "";
                foreach (var f in files)
                {
                    /* WebDAV looks for itself: there a folder only answers with a / at its end. */
                    var at = there.Profile.RemoteFolder;
                    foreach (var part in f.Parts[..^1])
                        if (made.Add(at = RemotePath.Combine(at, part)) && (there.Profile.Protocol == DeliveryProtocol.WebDav || !await there.Target.ExistsAsync(at, live).ConfigureAwait(false))) await there.Target.CreateFolderAsync(at, live).ConfigureAwait(false);
                    var shown = string.Join('/', f.Parts);
                    using var file = LocalFile.Open(f.Local, exactly: isFolder);
                    (var how, sha) = await sender.SendAsync(file, Remote(there, f.Parts), shown, live).ConfigureAwait(false);
                    if (how == How.Unchecked) unchecked_.Add(sender.UncheckedAs!); else if (how == How.WasThere) was++; else sent++;
                    if (isFolder) o.Line(new { @event = "file", name = shown, size = f.Size, sha256 = sha, state = how switch { How.Unchecked => "unchecked", How.WasThere => "was-there", _ => "done" } });
                }
                log.Settle();
                var bytes = files.Sum(f => f.Size);
                var one = isFolder ? null : sha;
                if (unchecked_.Count > 0)
                    return Result(o, "unchecked", $"{(isFolder ? Words.Files(unchecked_.Count) : name)} went to {there.Who}, but couldn't be read back there, so nobody knows whether the copy is good. It isn't under its real name.",
                        new { sha256 = one, size = bytes, files = files.Count, at = unchecked_.Take(100).ToList() });
                List<string>? deleted = null, left = null;
                string? trouble = null;
                if (job.Keep != null)
                {
                    meter.Begin("cleaning", name, -1);
                    /* The new copy is there and checked. Trouble with an old one doesn't change that. */
                    try { (deleted, left) = await sender.CleanAsync(job.Keep, Remote(there, [name]), live).ConfigureAwait(false); }
                    catch (Exception ex) when (!live.IsCancellationRequested) { trouble = Fail.From(ex, there.Who, true).Message; }
                }
                var say = sent == 0 ? $"{(isFolder ? "Everything" : name)} was already at {there.Who}, and is the same." : isFolder ? $"{Words.Files(sent)} ({Words.Size(bytes)} in the whole folder) went to {there.Who} and were checked there."
                    : $"{name} ({Words.Size(bytes)}) is at {there.Who} and was checked there.";
                if (deleted is { Count: > 0 }) say += $" {(deleted.Count == 1 ? "1 old copy was" : $"{deleted.Count} old copies were")} deleted.";
                if (trouble != null) say += " The old copies couldn't be cleaned up.";
                if (skipped > 0) say += $" {(skipped == 1 ? "1 link or other special file was" : $"{skipped} links or other special files were")} left out.";
                return Result(o, "ok", say, new { sha256 = one, size = bytes, files = files.Count, sent, wasThere = was, skipped, at = Remote(there, [name]), deleted, leftAlone = left, cleaning = trouble });
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { throw Here(ex) ?? Fail.From(ex, there.Who, connected: true); }
    }

    private static string Remote(There there, string[] parts) => parts.Aggregate(there.Profile.RemoteFolder, RemotePath.Combine);

    /// <summary>A file here that can't be read isn't the other side's doing.</summary>
    private static Fail? Here(Exception ex) => ex is UnauthorizedAccessException && ex.Message.StartsWith("Access to the path", StringComparison.Ordinal) ? new Fail("no-permission", "This user may not read that file on this Pi.", ex)
        : ex is FileNotFoundException ? new Fail("changed", "The file went away while it was being sent.", ex) : null;

    public static async Task<int> FetchAsync(Job job, Meter meter, Out o, CancellationToken ct)
    {
        Only(job, "fetch", true, job is { To: null, At: null, Name: null, Set: null, Keep: null });
        if (job is { Token: not null, TokenFile: not null }) throw new Fail("bad-job", "Give \"token\" or \"tokenFile\", not both.");
        using var f = new Fetcher(meter, o, job.LimitMbps, Secret.Read(job.Token, job.TokenFile, o, "token"));
        var got = await f.FetchAsync(job, ct).ConfigureAwait(false);
        var name = Path.GetFileName(job.FilePath);
        var more = new { path = job.FilePath, sha256 = got.Sha256, size = got.Size, wasThere = got.WasThere, expectedFrom = got.ExpectedFrom };
        return got.Checked ? Result(o, "ok", got.WasThere ? $"{name} was already here, and is the right file." : $"{name} ({Words.Size(got.Size)}) is here and is the right file.", more)
            : Result(o, "unchecked", $"{name} ({Words.Size(got.Size)}) is here, but there was no SHA-256 to compare it with.", more);
    }

    public static async Task<int> CheckAsync(Job job, Meter meter, Out o, CancellationToken ct)
    {
        Only(job, "check", (job.Path == null) != (job.At == null) && job.Sha256 != null, job is { To: null, Set: null, Keep: null, Url: null, Github: null, Token: null, TokenFile: null, Overwrite: false } && (job.At == null) == (job.Name == null));
        var expected = job.Expected!;
        string who, name, sha;
        if (job.At == null)
        {
            (who, name) = ("this Pi", Path.GetFileName(job.FilePath));
            if (!File.Exists(job.FilePath)) throw new Fail("not-found", "The file isn't there.");
            using var file = LocalFile.Open(job.FilePath);
            sha = await Sender.HashAsync(file.Path, meter, "checking", name, ct).ConfigureAwait(false);
        }
        else
        {
            await using var there = There.At(job.At, job.LimitMbps, meter, o);
            (who, name) = (there.Who, job.Name!);
            await there.Line.ReachAsync(ct).ConfigureAwait(false);
            try
            {
                sha = await there.Line.WatchAsync(async live =>
                {
                    meter.Begin("connecting", name, -1);
                    await there.OpenAsync(0, live).ConfigureAwait(false);
                    var at = name.Split('/').Aggregate(there.Profile.RemoteFolder, RemotePath.Combine);
                    var size = await there.Target.RemoteSizeAsync(at, live).ConfigureAwait(false) ?? (await there.Target.ExistsAsync(at, live).ConfigureAwait(false) ? -1 : throw new Fail("not-found", $"The file isn't there at {who}."));
                    meter.Begin("checking", name, size);
                    return await there.Target.RemoteSha256Async(at, live).ConfigureAwait(false) ?? throw new Fail("not-found", $"The file isn't there at {who}.");
                }, ct).ConfigureAwait(false);
            }
            catch (ArgumentException) { throw new Fail("bad-job", "\"name\" can't be used."); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { throw Fail.From(ex, who, connected: true); }
        }
        return sha.Equals(expected, StringComparison.OrdinalIgnoreCase) ? Result(o, "ok", $"{name} on {who} is the right file.", new { sha256 = expected })
            : Result(o, "mismatch", $"{name} on {who} is not the file that was expected.", new { expected, sha256 = sha.Length == 64 ? sha : null });
    }

    public static async Task<int> TestAsync(Job job, Meter meter, Out o, CancellationToken ct)
    {
        Only(job, "test", job.To != null, job is { Path: null, At: null, Name: null, Set: null, Keep: null, Url: null, Github: null, Token: null, TokenFile: null, Sha256: null, Overwrite: false });
        await using var there = There.At(job.To!, job.LimitMbps, meter, o);
        void Step(string step) => o.Line(new { @event = "step", step, ok = true });
        await there.Line.ReachAsync(ct).ConfigureAwait(false);
        if (there.Line.Knocks) Step("reach");
        try
        {
            return await there.Line.WatchAsync(async live =>
            {
                var caps = await there.OpenAsync(0, live).ConfigureAwait(false);
                if (there.NewKey) o.Line(new { @event = "new-key", key = caps.HostKeyFingerprint, say = $"{there.Who} is new. Its key is remembered from now on." });
                if (!there.Line.Knocks) Step("reach");
                Step("sign-in");
                var here = State.File_("tmp", $"test-{Guid.NewGuid():N}");
                var at = RemotePath.Combine(there.Profile.RemoteFolder, $".vx-test-{Guid.NewGuid():N}");
                try
                {
                    var small = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4096);
                    await File.WriteAllBytesAsync(here, small, live).ConfigureAwait(false);
                    await there.Target.UploadAsync(here, at, null, live).ConfigureAwait(false);
                    Step("write");
                    meter.Begin("checking", "a small file", small.Length);
                    var back = await there.Target.RemoteSha256Async(at, live).ConfigureAwait(false);
                    if (back != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(small)).ToLowerInvariant()) throw new Fail("damaged", $"What {there.Who} kept isn't what was sent.");
                    Step("check");
                }
                finally
                {
                    File.Delete(here);
                    if (!live.IsCancellationRequested) await there.Target.DeleteAsync(at, live).ConfigureAwait(false);
                }
                if (await there.Target.ExistsAsync(at, live).ConfigureAwait(false)) throw new Fail("no-permission", $"{there.Who} doesn't let this user delete a file.");
                Step("delete");
                return Result(o, "ok", $"{there.Who} works: reached, signed in, wrote, checked and deleted a small file. {(caps.FreeBytes is { } f ? Words.Size(f) + " is free." : "It doesn't say how much space is free.")}",
                    new { freeBytes = caps.FreeBytes, serverKey = string.IsNullOrEmpty(caps.HostKeyFingerprint) ? null : caps.HostKeyFingerprint });
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { throw Fail.From(ex, there.Who, connected: true); }
    }

    public static int ForgetKey(Job job, Out o)
    {
        Only(job, "forget-key", job.To is { Type: "sftp" }, true);
        There.KeysAreWhole();
        new HostKeyStore().Forget(job.To!.Host, job.To.PortOrUsual);
        return Result(o, "ok", $"The key of {job.To.Who} is forgotten. The next one it shows will be remembered.");
    }

    private static void Only(Job job, string command, bool has, bool nothingElse)
    {
        if (!has) throw new Fail("bad-job", $"Something is missing in this job for {command}. See the README.");
        if (!nothingElse) throw new Fail("bad-job", $"Something in this job doesn't belong to {command}. See the README.");
        _ = job;
    }
}
