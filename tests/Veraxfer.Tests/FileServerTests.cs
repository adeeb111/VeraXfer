using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Veraxfer.Engine.Serve;
using Xunit;

namespace Veraxfer.Tests;

public sealed class FileServerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vx-serve-").FullName;
    private readonly byte[] _data = RandomNumberGenerator.GetBytes(300_000);
    private readonly SharedFile _file;

    public FileServerTests()
    {
        File.WriteAllBytes(Path.Combine(_dir, "image.bin"), _data);
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), "not shared");
        _file = SharedFile.From(Path.Combine(_dir, "image.bin"));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private FileServer Start(TimeSpan? duration = null) => FileServer.Start(new[] { _file }, new ServeOptions
    {
        Address = IPAddress.Loopback, TftpPort = 0, HttpPort = 0, Duration = duration ?? TimeSpan.FromMinutes(1),
    });

    [Fact]
    public void Refuses_all_addresses_long_runs_and_odd_names()
    {
        Assert.Throws<ArgumentException>(() => FileServer.Start(new[] { _file }, new ServeOptions { Address = IPAddress.Any }));
        Assert.Throws<ArgumentException>(() => FileServer.Start(new[] { _file }, new ServeOptions { Address = IPAddress.Loopback, Duration = TimeSpan.FromHours(9) }));
        Assert.Throws<ArgumentException>(() => FileServer.Start(Array.Empty<SharedFile>(), new ServeOptions { Address = IPAddress.Loopback }));
        Assert.False(FileServer.SafeName("../secret.txt"));
        Assert.False(FileServer.SafeName("a\\b"));
        Assert.True(FileServer.SafeName("junos-24.4R1.tgz"));
    }

    [Fact]
    public async Task Http_serves_shared_files_only_and_logs_the_hash()
    {
        await using var server = Start();
        var log = new List<ServedFetch>();
        server.Fetched += f => { lock (log) log.Add(f); };
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.HttpPort}/"), Timeout = TimeSpan.FromSeconds(20) };
        Assert.Equal(_data, await http.GetByteArrayAsync("image.bin"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("secret.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("..%2Fsecret.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsync("image.bin", new ByteArrayContent(new byte[] { 1 }))).StatusCode);
        Assert.Contains(_file.Sha256, await http.GetStringAsync(""));
        await Task.Delay(200);
        lock (log)
        {
            var ok = Assert.Single(log, f => f.Complete);
            Assert.Equal(_data.Length, ok.Bytes);
            Assert.Equal(_file.Sha256, ok.Sha256);
        }
    }

    [Fact]
    public async Task Tftp_sends_the_file_with_blksize_and_refuses_uploads()
    {
        await using var server = Start();
        var target = new IPEndPoint(IPAddress.Loopback, server.TftpPort);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendAsync(Request(1, "image.bin", ("blksize", "1428"), ("tsize", "0")), target);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var oack = await udp.ReceiveAsync(cts.Token);
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(oack.Buffer));
        Assert.Contains("1428", Encoding.ASCII.GetString(oack.Buffer));
        Assert.Contains(_data.Length.ToString(), Encoding.ASCII.GetString(oack.Buffer));
        var peer = oack.RemoteEndPoint;
        Assert.NotEqual(server.TftpPort, peer.Port);
        await udp.SendAsync(Ack(0), peer);

        using var got = new MemoryStream();
        while (true)
        {
            var d = await udp.ReceiveAsync(cts.Token);
            Assert.Equal(3, BinaryPrimitives.ReadUInt16BigEndian(d.Buffer));
            var block = BinaryPrimitives.ReadUInt16BigEndian(d.Buffer.AsSpan(2));
            got.Write(d.Buffer, 4, d.Buffer.Length - 4);
            await udp.SendAsync(Ack(block), peer);
            if (d.Buffer.Length - 4 < 1428) break;
        }
        Assert.Equal(_data, got.ToArray());

        await udp.SendAsync(Request(2, "image.bin"), target);
        var refused = await udp.ReceiveAsync(cts.Token);
        Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(refused.Buffer));

        await udp.SendAsync(Request(1, "../secret.txt"), target);
        var missing = await udp.ReceiveAsync(cts.Token);
        Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(missing.Buffer));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(missing.Buffer.AsSpan(2)));
    }

    [Fact]
    public async Task Stops_by_itself()
    {
        await using var server = Start(TimeSpan.FromSeconds(1));
        await Task.Delay(1800);
        Assert.False(server.Running);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"http://127.0.0.1:{server.HttpPort}/image.bin"));
    }

    private static byte[] Request(ushort op, string name, params (string, string)[] options)
    {
        using var m = new MemoryStream();
        m.WriteByte(0); m.WriteByte((byte)op);
        void Z(string s) { m.Write(Encoding.ASCII.GetBytes(s)); m.WriteByte(0); }
        Z(name); Z("octet");
        foreach (var (k, v) in options) { Z(k); Z(v); }
        return m.ToArray();
    }

    private static byte[] Ack(ushort block)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(p, 4);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), block);
        return p;
    }
}
