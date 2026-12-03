using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

// Security regression tests. Every class carries Category=Security: the release gate runs
// `dotnet test --filter Category=Security` and a failure blocks the release.

/// <summary>Reproducible pseudo-random input for the fuzz tests (a seed in the test name reproduces a failure).</summary>
internal sealed class Fuzz
{
    private ulong _s;
    public Fuzz(ulong seed) { _s = seed == 0 ? 0x9E3779B97F4A7C15UL : seed; }
    public ulong Next() { _s ^= _s << 13; _s ^= _s >> 7; _s ^= _s << 17; return _s; }
    public int Int(int max) => (int)(Next() % (ulong)max);

    private const string Nasty = "./\\:*?\"<>|\0\r\n\t\u001b‮​ '`$;&()[]{}%~#!-_=+ CON NUL COM1 .. ...";

    public string Text(int maxLen)
    {
        var sb = new StringBuilder();
        var n = Int(maxLen + 1);
        for (var i = 0; i < n; i++)
        {
            sb.Append((Next() % 4) switch
            {
                0 => Nasty[Int(Nasty.Length)],
                1 => (char)('a' + Int(26)),
                2 => (char)Int(0x80),
                _ => (char)(0xA0 + Int(0x2F00)),
            });
        }
        return sb.ToString();
    }
}

[Trait("Category", "Security")]
public class PathSecurityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vxsec-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "vxsec-out-" + Guid.NewGuid().ToString("N"));

    public PathSecurityTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    [Fact]
    public void Fuzz_local_names_never_escape_the_folder()
    {
        var fuzz = new Fuzz(20261129);
        var root = Path.GetFullPath(_root) + Path.DirectorySeparatorChar;
        for (var i = 0; i < 20_000; i++)
        {
            var input = fuzz.Text(40);
            var safe = SegmentedDownloader.SafeName(input);
            Assert.False(string.IsNullOrEmpty(safe));
            Assert.DoesNotContain('/', safe);
            Assert.DoesNotContain('\\', safe);
            Assert.DoesNotContain(':', safe);
            Assert.True(safe.All(c => c >= 32 && c != 127), $"control character kept for input #{i}");
            Assert.NotEqual("..", safe);
            var full = SegmentedDownloader.PathInside(_root, input);
            Assert.StartsWith(root, full, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Fuzz_remote_names_are_one_segment_without_control_characters()
    {
        var fuzz = new Fuzz(7);
        for (var i = 0; i < 20_000; i++)
        {
            var name = fuzz.Text(30);
            try
            {
                var path = RemotePath.Combine("/upload", name);
                Assert.StartsWith("/upload/", path, StringComparison.Ordinal);
                var segment = path["/upload/".Length..];
                Assert.DoesNotContain('/', segment);
                Assert.NotEqual("..", segment);
                Assert.True(path.All(c => !char.IsControl(c)));
            }
            catch (ArgumentException) { /* refused: fine */ }
        }
    }

    [Theory]
    [InlineData("report.bin\r\nDELE /etc/passwd")]
    [InlineData("a\nb")]
    [InlineData("nul\0byte")]
    [InlineData("../../etc/cron.d/x")]
    [InlineData("..")]
    [InlineData("sub/dir")]
    public void Ftp_command_injection_and_remote_traversal_are_refused(string name)
        => Assert.Throws<ArgumentException>(() => RemotePath.Combine("/upload", name));

    [Fact]
    public void Shell_quoting_survives_a_real_shell()
    {
        if (OperatingSystem.IsWindows()) return;   /* the remote side is a POSIX shell; Linux CI runs this */
        var fuzz = new Fuzz(42);
        for (var i = 0; i < 150; i++)
        {
            var value = fuzz.Text(24);
            if (value.Any(char.IsControl))
            {
                // control characters are refused outright (never quoted and sent): that is the safe outcome
                Assert.Throws<ArgumentException>(() => RemotePath.ShellQuote(value));
                continue;
            }
            var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("printf %s " + RemotePath.ShellQuote(value));
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            Assert.Equal(value, output);
        }
    }

    [Fact]
    public void Symlinked_part_file_is_never_written_through()
    {
        var target = Path.Combine(_outside, "victim.txt");
        File.WriteAllText(target, "original");
        var link = Path.Combine(_root, "file.bin.part");
        if (!TryLink(() => File.CreateSymbolicLink(link, target))) return;
        Assert.Throws<UnauthorizedAccessException>(() => LocalFiles.EnsureNotLink(link));
        Assert.Throws<UnauthorizedAccessException>(() => SegmentedDownloader.PathInside(_root, "file.bin.part"));
        Assert.Equal("original", File.ReadAllText(target));
    }

    [Fact]
    public void Linked_folder_inside_the_destination_is_refused()
    {
        var link = Path.Combine(_root, "sub");
        if (!TryLink(() => Directory.CreateSymbolicLink(link, _outside))) return;
        Assert.Throws<UnauthorizedAccessException>(() => LocalFiles.EnsureNotLink(Path.Combine(link, "x.bin"), _root));
    }

    [Fact]
    public void Windows_junction_inside_the_destination_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        var junction = Path.Combine(_root, "jn");
        var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "/c", "mklink", "/J", junction, _outside }) psi.ArgumentList.Add(a);
        using (var p = System.Diagnostics.Process.Start(psi)!) p.WaitForExit(10_000);
        Assert.True(Directory.Exists(junction), "junction was not created");
        Assert.Throws<UnauthorizedAccessException>(() => LocalFiles.EnsureNotLink(Path.Combine(junction, "x.bin"), _root));
    }

    private static bool TryLink(Action make)
    {
        try { make(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return false; }
    }

    public void Dispose()
    {
        foreach (var d in new[] { _root, _outside }) try { Directory.Delete(d, true); } catch (Exception) { }
    }
}

[Trait("Category", "Security")]
public class InputBoundsTests
{
    [Fact]
    public void Import_list_with_too_many_entries_is_refused()
    {
        var lines = Enumerable.Range(0, ManifestParser.MaxEntries + 5).Select(i => $"https://example.com/f{i}.bin");
        Assert.Throws<InvalidDataException>(() => ManifestParser.ParseCsv(lines));
    }

    [Fact]
    public void Oversized_json_list_is_refused_before_parsing()
        => Assert.Throws<InvalidDataException>(() => ManifestParser.ParseJson(new string(' ', (int)ManifestParser.MaxFileBytes + 1)));

    [Fact]
    public void Fuzz_manifest_parser_only_fails_cleanly()
    {
        var fuzz = new Fuzz(99);
        for (var i = 0; i < 5_000; i++)
        {
            var text = fuzz.Text(200);
            ManifestParser.ParseCsv(text.Split('\n'));
            try { ManifestParser.ParseJson(text); }
            catch (System.Text.Json.JsonException) { }
            catch (InvalidDataException) { }
        }
    }

    [Theory]
    [InlineData("[[0,5,10],[5,8,20]]", 20)]   /* overlapping ranges */
    [InlineData("[[0,30,40]]", 20)]          /* past the end of the file */
    [InlineData("[[10,5,20]]", 20)]          /* next before start */
    [InlineData("[[0,1]]", 20)]              /* malformed */
    [InlineData("[]", 20)]                   /* nothing */
    [InlineData("[[0,5,10],[15,15,20]]", 20)] /* a gap that would never be downloaded */
    [InlineData("[[0,5,10]]", 20)]            /* does not reach the end of the file */
    public void Forged_or_damaged_checkpoint_is_ignored(string segments, long length)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vxcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var part = Path.Combine(dir, "f.bin.part");
            File.WriteAllBytes(part, new byte[length]);
            File.WriteAllText(Checkpoint.PathFor(part), $"{{\"Url\":\"https://x/f\",\"Length\":{length},\"StrongETag\":\"\\\"a\\\"\",\"Segments\":{segments}}}");
            Assert.Null(Checkpoint.TryLoad(part));
            File.WriteAllText(Checkpoint.PathFor(part), "{ not json");
            Assert.Null(Checkpoint.TryLoad(part));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void No_recursive_delete_exists_anywhere()
    {
        // VeraXfer deletes only its own probe and staged files, one by one. A recursive delete is a new risk and must
        // come with its own review; this test makes adding one a deliberate act.
        var names = typeof(IDeliveryTarget).GetMethods().Select(m => m.Name)
            .Concat(typeof(SftpTarget).GetMethods().Select(m => m.Name))
            .Concat(typeof(FtpTarget).GetMethods().Select(m => m.Name));
        Assert.DoesNotContain(names, n => n.Contains("Recursive", StringComparison.OrdinalIgnoreCase)
                                          || (n.Contains("Delete", StringComparison.OrdinalIgnoreCase) && n.Contains("Dir", StringComparison.OrdinalIgnoreCase)));
        // the one delete there is removes a single file (VeraXfer's own staged upload)
        Assert.All(typeof(IDeliveryTarget).GetMethods().Where(m => m.Name.Contains("Delete")),
            m => Assert.Equal(new[] { typeof(string), typeof(CancellationToken) }, m.GetParameters().Select(x => x.ParameterType)));
        var root = FindRepoRoot();
        if (root == null) return;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            var text = File.ReadAllText(file);
            /* Reviewed exceptions, approved by the owner on 2026-12-01 for 0.2.1, each one exact call site:
               - SFTP RMDIR of one folder: SSH.NET's DeleteDirectory is not recursive and the server refuses a folder
                 with anything in it (SftpTarget.DeleteEmptyFolderAsync, used by Clean up backups).
               - Explorer's Delete on this PC sends a folder to the Recycle Bin: recoverable, and confirmed first. */
            string[] allowed =
            {
                "Session.Sftp.DeleteDirectory(remotePath)",
                "Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(i.FullName, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin)",
            };
            foreach (var a in allowed) text = text.Replace(a, "");
            Assert.DoesNotContain("DeleteDirectory(", text);
            Assert.DoesNotContain("RecycleOption.DeletePermanently", text);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, @"Directory\.Delete\([^)]*true"), $"recursive delete in {file}");
        }
    }

    internal static string? FindRepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Veraxfer.sln"))) return d.FullName;
        return null;
    }
}

[Trait("Category", "Security")]
public class CredentialLeakTests
{
    private const string Password = "S3cret-Canary-7f3a9"; /* gitleaks:allow (a test canary, not a credential) */

    [Fact]
    public void Saved_settings_never_hold_a_password()
    {
        var broker = new SecretBroker(new MemorySecretStore());
        var p = new DestinationProfile { Name = "srv", Host = "h", Username = "u" };
        broker.Keep(p.SecretKey, Password, remember: false);
        var settings = new Veraxfer.Engine.Store.Settings();
        settings.Destinations.Add(p);
        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        Assert.DoesNotContain(Password, json);
    }

    [Fact]
    public async Task Failed_login_message_never_holds_the_password()
    {
        await using var server = new FakeFtpServer(cmd => cmd.StartsWith("USER") ? "331 Password required" : cmd.StartsWith("PASS") ? "530 Login incorrect" : "502 No");
        var broker = new SecretBroker(new MemorySecretStore());
        var asked = 0;
        broker.Ask = (_, _) => { asked++; return Password; };
        var p = server.Profile(DeliveryProtocol.Ftp);
        var target = DeliveryTargets.Factory(broker, new HostKeyStore(Path.GetTempFileName()))(p);
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.PreflightAsync(1, CancellationToken.None));
        Assert.DoesNotContain(Password, ex.ToString());
        // authentication failure: the rejected password is forgotten, so the next attempt asks again
        Assert.Null(broker.Get(p.SecretKey));
        Assert.Equal(1, asked);
    }
}

[Trait("Category", "Security")]
public class FtpProtocolSecurityTests
{
    [Fact]
    public async Task Ftps_never_falls_back_to_plain_text()
    {
        // The server refuses AUTH TLS: VeraXfer must stop before sending the user name or the password.
        await using var server = new FakeFtpServer(cmd => cmd.StartsWith("AUTH") ? "502 TLS not available" : "331 go on");
        var broker = new SecretBroker(new MemorySecretStore()) { Ask = (_, _) => "pw" };
        var target = DeliveryTargets.Factory(broker, new HostKeyStore(Path.GetTempFileName()))(server.Profile(DeliveryProtocol.Ftps));
        await Assert.ThrowsAnyAsync<Exception>(() => target.PreflightAsync(1, CancellationToken.None));
        Assert.DoesNotContain(server.Received, c => c.StartsWith("USER") || c.StartsWith("PASS"));
    }

    [Fact]
    public async Task Malformed_greeting_fails_cleanly()
    {
        await using var server = new FakeFtpServer(_ => "garbage", greeting: "ÿþ not ftp at all");
        var target = DeliveryTargets.Factory(new SecretBroker(new MemorySecretStore()) { Ask = (_, _) => "pw" }, new HostKeyStore(Path.GetTempFileName()))(server.Profile(DeliveryProtocol.Ftp));
        var run = target.PreflightAsync(1, CancellationToken.None);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(90)));
        Assert.Same(run, done);
        Assert.True(run.IsFaulted);
    }

    [Fact]
    public async Task Endless_reply_without_line_end_does_not_hang()
    {
        await using var server = new FakeFtpServer(_ => "331 x", greeting: "220-" + new string('A', 2_000_000));
        var target = DeliveryTargets.Factory(new SecretBroker(new MemorySecretStore()) { Ask = (_, _) => "pw" }, new HostKeyStore(Path.GetTempFileName()))(server.Profile(DeliveryProtocol.Ftp));
        var run = target.PreflightAsync(1, CancellationToken.None);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(90)));
        Assert.Same(run, done);
        Assert.True(run.IsFaulted);
    }
}

/// <summary>A scripted FTP control-channel server on loopback: records every command it receives.</summary>
internal sealed class FakeFtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _received = new();
    public IReadOnlyList<string> Received { get { lock (_received) return _received.ToList(); } }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeFtpServer(Func<string, string> reply, string greeting = "220 fake ftp")
    {
        _listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                using var stream = client.GetStream();
                var writer = new StreamWriter(stream, Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };
                var reader = new StreamReader(stream, Encoding.Latin1);
                await writer.WriteLineAsync(greeting);
                while (!_cts.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (line == null) break;
                    lock (_received) _received.Add(line);
                    if (line.StartsWith("QUIT")) { await writer.WriteLineAsync("221 bye"); break; }
                    await writer.WriteLineAsync(reply(line));
                }
            }
            catch (Exception) { }
        });
    }

    public DestinationProfile Profile(DeliveryProtocol protocol) => new()
    {
        Name = "fake", Protocol = protocol, Host = "127.0.0.1", Port = Port, Username = "user", RemoteFolder = "/",
        PlainFtpAccepted = protocol == DeliveryProtocol.Ftp,
    };

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}

[Trait("Category", "Security")]
public sealed class DownloadSecurityTests : IDisposable
{
    private readonly HttpListener _listener;
    private readonly string _prefix;
    private readonly byte[] _file = RandomNumberGenerator.GetBytes(6_000_000);
    private readonly string _out = Path.Combine(Path.GetTempPath(), "vxdlsec-" + Guid.NewGuid().ToString("N"));
    private string _mode = "normal";
    private int _blipped;

    public DownloadSecurityTests()
    {
        Directory.CreateDirectory(_out);
        (_listener, _prefix) = TestHttp.Start(40001, 60000);
        _ = Task.Run(Serve);
    }

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                var res = ctx.Response;
                try
                {
                    if (_mode is "liar" or "stall")
                    {
                        /* One-connection servers: no ranges, no ETag. The probe (Range 0-0) is ignored. */
                        var probe = ctx.Request.Headers["Range"] != null;
                        if (_mode == "liar")
                        {
                            /* Says 1,000 bytes to the probe, then sends the whole 6 MB to the real request. */
                            var n = probe ? 1000 : _file.Length;
                            res.ContentLength64 = n;
                            await res.OutputStream.WriteAsync(_file.AsMemory(0, n));
                        }
                        else
                        {
                            res.SendChunked = true;
                            await res.OutputStream.WriteAsync(_file.AsMemory(0, 65536));
                            await res.OutputStream.FlushAsync();
                            if (!probe) await Task.Delay(TimeSpan.FromSeconds(30));
                        }
                        res.Close();
                        return;
                    }
                    res.Headers["ETag"] = "\"v1\"";
                    res.Headers["Accept-Ranges"] = "bytes";
                    if (_mode == "huge")
                    {
                        res.Headers["Content-Range"] = "bytes 0-0/999999999999999";
                        res.StatusCode = 206;
                        res.ContentLength64 = 1;
                        await res.OutputStream.WriteAsync(new byte[1]);
                        res.Close();
                        return;
                    }
                    long from = 0, to = _file.Length - 1;
                    var range = ctx.Request.Headers["Range"];
                    if (_mode == "silent" && range != null && !range.EndsWith("=0-0", StringComparison.Ordinal))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30));   /* accepts, never answers (the probe is answered) */
                        res.Abort();
                        return;
                    }
                    if (range != null)
                    {
                        var spec = range["bytes=".Length..].Split('-');
                        from = long.Parse(spec[0]);
                        if (spec[1].Length > 0) to = long.Parse(spec[1]);
                        res.StatusCode = 206;
                        // "badrange": every data request (not the 1-byte probe) is answered with a different range
                        var claimedFrom = _mode == "badrange" && to > from ? from + 4096 : from;
                        res.Headers["Content-Range"] = $"bytes {claimedFrom}-{to}/{_file.Length}";
                    }
                    res.ContentLength64 = to - from + 1;
                    /* "blip": the very first data request is cut off part-way, like a reset connection. */
                    var cutOff = _mode == "blip" && to > from && Interlocked.Exchange(ref _blipped, 1) == 0;
                    for (var p = from; p <= to; p += 65536)
                    {
                        if (cutOff && p > from) { res.Abort(); return; }
                        await res.OutputStream.WriteAsync(_file.AsMemory((int)p, (int)Math.Min(65536, to - p + 1)));
                        if (_mode == "slow") await Task.Delay(3);
                    }
                    res.Close();
                }
                catch (Exception) { try { res.Abort(); } catch (Exception) { } }
            });
        }
    }

    private SegmentedDownloader New(string name) => new(new DownloadRequest
    {
        Url = new Uri(_prefix + name), OutputFolder = _out, FileName = name, AutoFindHash = false,
        ExpectedSha256 = Convert.ToHexString(SHA256.HashData(_file)),
    }, new LinkManager(), new RateLimiter());

    [Fact]
    public async Task Planted_part_link_is_never_written_through()
    {
        var victim = Path.Combine(Path.GetTempPath(), "vxvictim-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(victim, "original");
        try
        {
            try { File.CreateSymbolicLink(Path.Combine(_out, "linked.bin.part"), victim); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            var d = New("linked.bin");
            await d.RunAsync(CancellationToken.None);
            Assert.Equal(DownloadState.Failed, d.State);
            Assert.Equal("original", File.ReadAllText(victim));
        }
        finally { File.Delete(victim); }
    }

    [Fact]
    public async Task Server_answering_the_wrong_range_never_produces_a_finished_file()
    {
        _mode = "badrange";
        var d = New("badrange.bin");
        var run = d.RunAsync(CancellationToken.None);
        // it must give up on its own, not loop
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(90))));
        Assert.Equal(DownloadState.Failed, d.State);
        Assert.False(File.Exists(Path.Combine(_out, "badrange.bin")));
        Assert.Contains("different byte range", d.Error ?? "");
    }

    [Fact]
    public async Task Server_that_never_sends_data_is_given_up()
    {
        _mode = "silent";
        var d = new SegmentedDownloader(new DownloadRequest
        {
            Url = new Uri(_prefix + "silent.bin"), OutputFolder = _out, FileName = "silent.bin", AutoFindHash = false,
        }, new LinkManager(), new RateLimiter()) { RequestTimeout = TimeSpan.FromSeconds(1) };
        var run = d.RunAsync(CancellationToken.None);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60))));
        Assert.Equal(DownloadState.Failed, d.State);
        Assert.Contains(d.Story, s => s.Text.Contains("without sending data"));
    }

    [Fact]
    public async Task One_connection_server_cannot_send_more_than_it_declared()
    {
        _mode = "liar";
        var d = New("liar.bin");
        await d.RunAsync(CancellationToken.None);
        Assert.Equal(DownloadState.Failed, d.State);
        Assert.Contains("more than", d.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_out, "liar.bin")));
    }

    [Fact]
    public async Task One_connection_server_that_stops_sending_is_given_up()
    {
        _mode = "stall";
        var d = new SegmentedDownloader(new DownloadRequest
        {
            Url = new Uri(_prefix + "stall.bin"), OutputFolder = _out, FileName = "stall.bin", AutoFindHash = false,
        }, new LinkManager(), new RateLimiter()) { SingleIdleTimeout = TimeSpan.FromSeconds(1) };
        var run = d.RunAsync(CancellationToken.None);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
        Assert.Equal(DownloadState.Failed, d.State);
        Assert.Contains("stopped sending", d.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_reset_connection_does_not_end_a_single_link_download()
    {
        _mode = "blip";
        var d = New("blip.bin");
        await d.RunAsync(CancellationToken.None);
        Assert.Equal(DownloadState.Completed, d.State);
        Assert.Equal(_file, File.ReadAllBytes(Path.Combine(_out, "blip.bin")));
    }

    [Fact]
    public async Task Absurd_size_is_refused_without_allocating_it()
    {
        _mode = "huge";
        var d = New("huge.bin");
        var run = d.RunAsync(CancellationToken.None);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60))));
        Assert.Equal(DownloadState.Failed, d.State);
        var part = Path.Combine(_out, "huge.bin.part");
        Assert.True(!File.Exists(part) || new FileInfo(part).Length < 1_000_000_000);
    }

    [Fact]
    public async Task Cancelling_at_random_moments_never_corrupts_the_result()
    {
        _mode = "slow";
        var fuzz = new Fuzz(31337);
        for (var round = 0; round < 6; round++)
        {
            var d = New("race.bin");
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150 + fuzz.Int(600)));
            await d.RunAsync(cts.Token);
            if (d.State == DownloadState.Completed) break;
            Assert.Equal(DownloadState.Paused, d.State);
        }
        _mode = "normal";
        var last = New("race.bin");
        await last.RunAsync(CancellationToken.None);
        var final = Path.Combine(_out, "race.bin");
        Assert.True(File.Exists(final), $"state {last.State}: {last.Error}");
        Assert.Equal(_file, File.ReadAllBytes(final));
    }

    public void Dispose()
    {
        _listener.Stop();
        try { Directory.Delete(_out, true); } catch (Exception) { }
    }
}

/// <summary>Against the real servers in CI (skipped when their environment variables are missing).</summary>
[Trait("Category", "Security")]
public sealed class ServerSecurityTests
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    private static DestinationProfile? Sftp(MemorySecretStore secrets, string? password = null)
    {
        if (Env("VX_SFTP_HOST") is not { } host) return null;
        var p = new DestinationProfile
        {
            Name = "sec-sftp-" + Guid.NewGuid().ToString("N")[..6], Protocol = DeliveryProtocol.Sftp, Host = host,
            Port = int.Parse(Env("VX_SFTP_PORT") ?? "22"), Username = Env("VX_SFTP_USER")!, RemoteFolder = Env("VX_SFTP_FOLDER") ?? "/config",
        };
        secrets.Set(p.SecretKey, password ?? Env("VX_SFTP_PASSWORD"));
        return p;
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Unknown_ssh_server_is_refused_when_nobody_can_approve()
    {
        var secrets = new MemorySecretStore();
        if (Sftp(secrets) is not { } p) return;
        var unattended = new HostKeyStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));   /* no ApproveNewHost */
        await using var target = DeliveryTargets.Factory(secrets, unattended)(p);
        await Assert.ThrowsAsync<HostKeyRejectedException>(() => target.PreflightAsync(1, CancellationToken.None));
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Wrong_ssh_password_is_refused_and_forgotten()
    {
        var store = new MemorySecretStore();
        if (Sftp(store, "definitely-wrong") is not { } p) return;
        var broker = new SecretBroker(new MemorySecretStore());
        broker.Keep(p.SecretKey, "definitely-wrong", remember: false);
        var keys = new HostKeyStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")) { ApproveNewHost = (_, _) => true };
        await using var target = DeliveryTargets.Factory(broker, keys)(p);
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.PreflightAsync(1, CancellationToken.None));
        Assert.DoesNotContain("definitely-wrong", ex.ToString());
        Assert.Null(broker.Get(p.SecretKey));
    }

    [ServerFact("VX_SFTPONLY_HOST")]
    public async Task Sftp_only_server_without_shell_still_delivers_verified()
    {
        if (Env("VX_SFTPONLY_HOST") is not { } host) return;
        var secrets = new MemorySecretStore();
        var p = new DestinationProfile
        {
            Name = "sec-sftponly", Protocol = DeliveryProtocol.Sftp, Host = host, Port = int.Parse(Env("VX_SFTPONLY_PORT") ?? "22"),
            Username = "vx", RemoteFolder = "/upload", MinimumCheck = RemoteCheckLevel.Verified,
        };
        secrets.Set(p.SecretKey, "vxpass");
        var keys = new HostKeyStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")) { ApproveNewHost = (_, _) => true };
        var dir = Path.Combine(Path.GetTempPath(), "vxso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "only-sftp.bin");
        var bytes = RandomNumberGenerator.GetBytes(1_000_000);
        await File.WriteAllBytesAsync(file, bytes);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var coordinator = new DeliveryCoordinator(DeliveryTargets.Factory(secrets, keys)) { MaxAttempts = 1 };
        var run = new DeliveryRun { Destination = p };
        await coordinator.DeliverAsync(run, file, sha, null, CancellationToken.None);
        Assert.Equal(DeliveryStep.Done, run.Step);
        Assert.Equal(RemoteCheckLevel.Verified, run.Check);   /* read-back, since the server runs no commands */
        Directory.Delete(dir, true);
    }

    [ServerFact("VX_FTPS_HOST")]
    public async Task Untrusted_tls_certificate_is_refused_until_approved()
    {
        if (Env("VX_FTPS_HOST") is not { } host) return;
        var secrets = new MemorySecretStore();
        var p = new DestinationProfile
        {
            Name = "sec-ftps", Protocol = DeliveryProtocol.Ftps, Host = host, Port = int.Parse(Env("VX_FTPS_PORT") ?? "21"),
            Username = Env("VX_FTP_USER")!, RemoteFolder = "/",
        };
        secrets.Set(p.SecretKey, Env("VX_FTP_PASSWORD"));
        var unattended = new HostKeyStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        await using (var target = DeliveryTargets.Factory(secrets, unattended)(p))
            await Assert.ThrowsAnyAsync<Exception>(() => target.PreflightAsync(1, CancellationToken.None));

        var approving = new HostKeyStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")) { ApproveNewHost = (_, _) => true };
        await using (var target = DeliveryTargets.Factory(secrets, approving)(p))
        {
            var caps = await target.PreflightAsync(1, CancellationToken.None);
            Assert.NotNull(caps);
        }
    }
}

[Trait("Category", "Security")]
public class MasterVaultTests
{
    [Fact]
    public void Sealed_passwords_open_only_with_the_master_password()
    {
        var salt = MasterVault.NewSalt();
        var key = MasterVault.DeriveKey("correct horse", salt);
        var sealedVault = MasterVault.Seal(key, salt, new Dictionary<string, string> { ["dest:lab"] = "s3cret" });
        Assert.DoesNotContain("s3cret", System.Text.Json.JsonSerializer.Serialize(sealedVault), StringComparison.Ordinal);

        Assert.Equal("s3cret", MasterVault.Open(MasterVault.DeriveKey("correct horse", salt), sealedVault)!["dest:lab"]);
        Assert.Null(MasterVault.Open(MasterVault.DeriveKey("wrong horse", salt), sealedVault));

        /* A changed byte is detected, never decrypted into garbage. */
        var data = Convert.FromBase64String(sealedVault.Data);
        data[0] ^= 1;
        sealedVault.Data = Convert.ToBase64String(data);
        Assert.Null(MasterVault.Open(key, sealedVault));
    }

    [Fact]
    public void Envelope_is_told_apart_from_the_plain_list()
    {
        var plain = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["dest:a"] = "x" });
        Assert.False(MasterVault.TryRead(plain, out _));
        var salt = MasterVault.NewSalt();
        var env = MasterVault.Seal(MasterVault.DeriveKey("pw-12345", salt), salt, new Dictionary<string, string>());
        Assert.True(MasterVault.TryRead(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(env), out var read));
        Assert.Equal(MasterVault.Iterations, read!.Iterations);
    }

    [Fact]
    public void Default_key_stretching_is_strong() => Assert.True(MasterVault.Iterations >= 600_000);
}
