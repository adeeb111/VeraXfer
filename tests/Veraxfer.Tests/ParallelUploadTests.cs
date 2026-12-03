using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>An in-memory server that takes pieces; can refuse extra connections or fail writes.</summary>
public sealed class MemParallel(long size, int max = 4, int refuseAfter = int.MaxValue, int failWrites = 0) : IParallelUpload
{
    public readonly byte[] Data = new byte[size];
    public int Opened, Written, FailuresLeft = failWrites;
    public bool WantsParallel(long s) => true;
    public long PieceSize(long s) => 1000;
    public int MaxConnections => max;
    public RateLimiter? UploadLimiter => null;
    public Task BeginAsync(string remotePath, long s, UploadRecord record, bool resume, CancellationToken ct) => Task.CompletedTask;
    public Task FinishAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;
    public Task AbortAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;

    public Task<IPieceWriter> OpenWriterAsync(CancellationToken ct)
    {
        if (Interlocked.Increment(ref Opened) > refuseAfter) throw new IOException("too many sessions");
        return Task.FromResult<IPieceWriter>(new W(this));
    }

    private sealed class W(MemParallel s) : IPieceWriter
    {
        public async Task<string?> WriteAsync(string remotePath, int index, long offset, ReadOnlyMemory<byte> data, string sha, CancellationToken ct)
        {
            await Task.Delay(5, ct);
            if (Interlocked.Decrement(ref s.FailuresLeft) >= 0) throw new IOException("connection dropped");
            data.Span.CopyTo(s.Data.AsSpan((int)offset));
            Interlocked.Increment(ref s.Written);
            return null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

[Collection(AppDataCollection.Name)]
public class ParallelUploadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxpar").FullName;
    public ParallelUploadTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private (string Path, byte[] Bytes) MakeFile(int size)
    {
        var bytes = RandomNumberGenerator.GetBytes(size);
        var path = Path.Combine(_dir, "f.bin");
        File.WriteAllBytes(path, bytes);
        return (path, bytes);
    }

    private static UploadProgress Live(UploadRecord r) => new() { Pieces = r.PieceCount, PieceSize = r.PieceSize, Size = r.Size, Fill = new float[r.PieceCount], Owner = new int[r.PieceCount] };

    [Fact]
    public async Task Every_byte_arrives_in_place()
    {
        var (path, bytes) = MakeFile(10_500);
        var server = new MemParallel(bytes.Length);
        var record = UploadRecord.LoadOrNew("t1", bytes.Length, 1000);
        await ParallelUploader.RunAsync(server, path, "/x", record, Live(record), null, null, CancellationToken.None);
        Assert.Equal(bytes, server.Data);
        Assert.Equal(11, record.Done.Count);
    }

    [Fact]
    public async Task A_resumed_upload_sends_only_the_missing_pieces()
    {
        var (path, bytes) = MakeFile(5_000);
        var server = new MemParallel(bytes.Length);
        var record = UploadRecord.LoadOrNew("t2", bytes.Length, 1000);
        for (var i = 0; i < 3; i++) { record.Done[i] = null; bytes.AsSpan(i * 1000, 1000).CopyTo(server.Data.AsSpan(i * 1000)); }
        await ParallelUploader.RunAsync(server, path, "/x", record, Live(record), null, null, CancellationToken.None);
        Assert.Equal(2, server.Written);
        Assert.Equal(bytes, server.Data);
    }

    [Fact]
    public async Task A_dropped_connection_gives_its_piece_back()
    {
        var (path, bytes) = MakeFile(4_000);
        var server = new MemParallel(bytes.Length, failWrites: 2);
        var record = UploadRecord.LoadOrNew("t3", bytes.Length, 1000);
        await ParallelUploader.RunAsync(server, path, "/x", record, Live(record), null, null, CancellationToken.None);
        Assert.Equal(bytes, server.Data);
    }

    [Fact]
    public async Task A_server_that_refuses_extra_connections_still_gets_the_file()
    {
        var (path, bytes) = MakeFile(20_000);
        var server = new MemParallel(bytes.Length, max: 6, refuseAfter: 1);
        var record = UploadRecord.LoadOrNew("t4", bytes.Length, 1000);
        await ParallelUploader.RunAsync(server, path, "/x", record, Live(record), null, null, CancellationToken.None);
        Assert.Equal(bytes, server.Data);
    }

    [Fact]
    public void The_staged_name_is_the_same_for_the_same_file_and_place_only()
    {
        var a = UploadRecord.KeyFor("aa", "lab", "/srv/f.iso");
        Assert.Equal(a, UploadRecord.KeyFor("aa", "lab", "/srv/f.iso"));
        Assert.NotEqual(a, UploadRecord.KeyFor("ab", "lab", "/srv/f.iso"));
        Assert.NotEqual(a, UploadRecord.KeyFor("aa", "lab2", "/srv/f.iso"));
    }

    [Fact]
    public void A_record_for_a_different_size_starts_over()
    {
        var r = UploadRecord.LoadOrNew("t5", 5000, 1000);
        r.Done[0] = null;
        r.Save();
        Assert.Single(UploadRecord.LoadOrNew("t5", 5000, 1000).Done);
        Assert.Empty(UploadRecord.LoadOrNew("t5", 6000, 1000).Done);
    }
}
