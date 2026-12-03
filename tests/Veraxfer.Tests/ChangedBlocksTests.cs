using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

[Collection(AppDataCollection.Name)]
public class ChangedBlocksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxblocks").FullName;
    public ChangedBlocksTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static string Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    [Fact]
    public async Task Only_changed_blocks_are_sent_and_the_result_is_the_new_file()
    {
        const int block = 1000;
        var old = RandomNumberGenerator.GetBytes(10_500);
        var now = (byte[])old.Clone();
        now[2500] ^= 0xFF;
        now[9999] ^= 0xFF;
        var path = Path.Combine(_dir, "new.bin");
        File.WriteAllBytes(path, now);

        var local = await ChangedBlocks.LocalHashesAsync(path, block, CancellationToken.None);
        Assert.Equal(11, local.Count);
        /* The server's copy hashed the same way. */
        var remote = Enumerable.Range(0, 11).Select(i => Hex(old.AsSpan(i * block, Math.Min(block, old.Length - i * block)))).ToList();

        var record = UploadRecord.LoadOrNew("cb1", now.Length, block);
        Assert.Equal(9, ChangedBlocks.MarkSame(record, local, remote));

        var server = new MemParallel(now.Length);
        old.CopyTo(server.Data, 0);
        var live = new UploadProgress { Pieces = record.PieceCount, PieceSize = record.PieceSize, Size = record.Size, Fill = new float[record.PieceCount], Owner = new int[record.PieceCount] };
        await ParallelUploader.RunAsync(server, path, "/x", record, live, null, null, CancellationToken.None);
        Assert.Equal(2, server.Written);
        Assert.Equal(now, server.Data);
    }

    [Fact]
    public async Task Empty_and_exact_multiple_files_hash_like_dd()
    {
        var empty = Path.Combine(_dir, "e.bin");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.Equal(new[] { Hex(Array.Empty<byte>()) }, await ChangedBlocks.LocalHashesAsync(empty, 1000, CancellationToken.None));
        var exact = Path.Combine(_dir, "x.bin");
        File.WriteAllBytes(exact, new byte[2000]);
        Assert.Equal(2, (await ChangedBlocks.LocalHashesAsync(exact, 1000, CancellationToken.None)).Count);
    }

    [Fact]
    public void Server_answers_are_checked()
    {
        var h = new string('a', 64);
        Assert.Equal(2, ChangedBlocks.ParseHashes($"{h}  -\n{h}  -\n", 2)!.Count);
        Assert.Null(ChangedBlocks.ParseHashes($"{h}  -\n", 2));
        Assert.Null(ChangedBlocks.ParseHashes("sha256sum: not found\n", 1));
        Assert.Null(ChangedBlocks.ParseHashes(null, 1));
    }
}

public class StagedUploadsTests
{
    [Fact]
    public void Only_old_staged_files_count_as_abandoned()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0);
        var key = new string('a', 24);
        var list = new[]
        {
            new RemoteEntry($".vx-{key}.part", $"/w/.vx-{key}.part", false, 100, now.AddDays(-3)),
            new RemoteEntry($".vx-{new string('b', 24)}.part", "/w/b", false, 100, now.AddHours(-2)),
            new RemoteEntry(".vx-notakey.part", "/w/c", false, 100, now.AddDays(-9)),
            new RemoteEntry("report.part", "/w/d", false, 100, now.AddDays(-9)),
            new RemoteEntry($".vx-{key}.part", "/w/dir", true, 0, now.AddDays(-9)),
        };
        var old = StagedUploads.Abandoned(list, now, TimeSpan.FromDays(1));
        Assert.Equal($"/w/.vx-{key}.part", Assert.Single(old).FullPath);
        Assert.Equal(key, StagedUploads.KeyOf($".vx-{key}.part"));
        Assert.Null(StagedUploads.KeyOf(".vx-../x.part"));
    }
}
