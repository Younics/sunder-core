using System.IO.Compression;
using System.Security.Cryptography;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class RemoteHostsViewModelTests
{
    private static RuntimeBrowserChunk Compressed(RuntimeBrowserChunkRequest request, byte[] bytes)
    {
        var encoded = new byte[RuntimeBrowserChunk.MaxBytes];
        var count = Math.Min(RuntimeBrowserChunk.CompressedBlockBytes, bytes.Length - request.Offset);
        Assert.True(ZLibEncoder.TryCompress(bytes.AsSpan(request.Offset, count), encoded, out var length, 3));
        return new(request, bytes.Length, encoded.AsMemory(0, length)) { Zlib = true };
    }

    private static Task<CompanionPresentation.Inventory> InspectFileAsync(Session session, byte[] bytes)
    {
        var key = new RuntimeBrowserPresentationKey(session.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
        var file = new RuntimeBrowserFile("index.html", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        session.Metadata = request => new(request.Key, new('b', 64), 0, 1, 1, [Home], [file]);
        return CompanionPresentation.InspectAsync(session, key, default);
    }

    [Fact]
    public async Task CompressedRangesKeepOriginalOffsetsWhenAnInteriorBlockNeedsTwoPlainReplies()
    {
        const int block = RuntimeBrowserChunk.CompressedBlockBytes;
        var bytes = new byte[3 * block + 1303];
        new Random(1973).NextBytes(bytes.AsSpan(block, block));
        bytes[^1] = 1;
        var reads = new List<(int Offset, bool Compressed)>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var middle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session(new Directory().First)
        {
            DownloadWindow = 3,
            ZlibRanges = null,
            ReadRange = async (request, token) =>
            {
                reads.Add((request.Offset, request.AcceptZlib));
                if (request.Offset == 0) await first.Task.WaitAsync(token);
                if (request.Offset >= block && request.Offset < 2 * block)
                {
                    await middle.Task.WaitAsync(token);
                    return new(request, bytes.Length, bytes.AsMemory(request.Offset, RuntimeBrowserChunk.MaxBytes));
                }
                if (request.Offset == 3 * block) tail.SetResult();
                return Compressed(request, bytes);
            },
        };
        var assets = new Assets();
        var inventory = await InspectFileAsync(session, bytes);
        var progress = new List<int>();
        var download = new CompanionPresentation(assets).DownloadAsync(session, inventory, progress.Add, default);
        Assert.Equal([(0, true)], reads);
        first.SetResult();
        await tail.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(assets.Files);
        middle.SetResult();
        Assert.Equal(bytes, (await download)[Entry.Name]);
        Assert.True(session.ZlibRanges);
        Assert.Equal([(0, true), (block, true), (2 * block, true), (3 * block, true),
            (block + RuntimeBrowserChunk.MaxBytes, false)], reads);
        Assert.Equal([33, 66, 99, 100], progress);
        Assert.Equal(bytes, Assert.Single(assets.Files).Value);
    }

    [Theory]
    [InlineData(false, CompanionMessage.Unsupported)]
    [InlineData(true, CompanionMessage.Unsupported)]
    [InlineData(true, CompanionMessage.Invalid)]
    [InlineData(true, CompanionMessage.Stale)]
    public async Task CompressedRangesOnlyRetryTheFirstRejectedRequestOnCapableConnections(bool prepare, byte code)
    {
        var reads = new List<RuntimeBrowserChunkRequest>();
        var session = new Session(new Directory().First)
        {
            CanPrepare = prepare,
            ZlibRanges = null,
            Range = request =>
            {
                reads.Add(request);
                if (request.AcceptZlib) throw new CompanionRequestException(code);
                return Range(request);
            },
        };
        var inventory = await InspectFileAsync(session, Index);
        Task<IReadOnlyDictionary<string, byte[]>> Fetch() =>
            new CompanionPresentation().DownloadAsync(session, inventory, _ => { }, default);
        if (code == CompanionMessage.Stale)
        {
            Assert.Equal(code, (await Assert.ThrowsAsync<CompanionRequestException>(Fetch)).Code);
            Assert.True(Assert.Single(reads).AcceptZlib);
            Assert.Null(session.ZlibRanges);
            return;
        }
        Assert.Equal(Index, (await Fetch())[Entry.Name]);
        if (prepare)
        {
            Assert.True(reads[0].AcceptZlib);
            Assert.Equal(reads[0] with { AcceptZlib = false }, reads[1]);
            Assert.False(session.ZlibRanges);
            reads.RemoveAt(0);
        }
        Assert.Equal(Index, (await Fetch())[Entry.Name]);
        Assert.All(reads, r => Assert.False(r.AcceptZlib));
        Assert.Equal([0, RuntimeBrowserChunk.MaxBytes, 0, RuntimeBrowserChunk.MaxBytes], reads.Select(r => r.Offset));
    }

    [Fact]
    public async Task CompressedRangesRejectInvalidStreamsAndWrongFileBytesBeforeSaving()
    {
        var session = new Session(new Directory().First) { ZlibRanges = null };
        var inventory = await InspectFileAsync(session, Index);
        var request = new RuntimeBrowserChunkRequest(inventory.First.Key, inventory.First.ProjectionIdentity, Entry.Sha256, 0)
            { AcceptZlib = true };
        var good = Compressed(request, Index);
        var corrupt = good.Data.ToArray();
        corrupt[^1] ^= 1;
        var modified = Index.ToArray();
        modified[^1] = 1;
        var cache = new Assets();
        foreach (var data in new ReadOnlyMemory<byte>[]
        {
            good.Data[..^1], good.Data.ToArray().Append((byte)0).ToArray(), corrupt,
            good.Data.ToArray().Concat(good.Data.ToArray()).ToArray(),
            Compressed(request, new byte[Index.Length - 1]).Data,
            Compressed(request, new byte[Index.Length + 1]).Data,
            Compressed(request, modified).Data,
        })
        {
            var calls = 0;
            session.Range = actual =>
            {
                ++calls;
                Assert.Equal(request, actual);
                return good with { Data = data };
            };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new CompanionPresentation(cache).DownloadAsync(session, inventory, _ => { }, default));
            Assert.Equal(1, calls);
            Assert.Empty(cache.Files);
        }
    }

    [Fact]
    public async Task CompressedRangesDrainAfterALaterRejectionAndResumeOnANewConnection()
    {
        const int block = RuntimeBrowserChunk.CompressedBlockBytes;
        var bytes = new byte[3 * block];
        var reads = new List<int>();
        var drained = false;
        var session = new Session(new Directory().First)
        {
            ZlibRanges = null,
            DownloadWindow = 2,
            ReadRange = async (request, token) =>
            {
                Assert.True(request.AcceptZlib);
                reads.Add(request.Offset);
                if (request.Offset == block) throw new CompanionRequestException(CompanionMessage.Unsupported);
                if (request.Offset == 2 * block)
                {
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { drained = true; }
                }
                return Compressed(request, bytes);
            },
        };
        var inventory = await InspectFileAsync(session, bytes);
        var cache = new CompanionPresentation();
        await Assert.ThrowsAsync<CompanionRequestException>(() => cache.DownloadAsync(session, inventory, _ => { }, default));
        Assert.True(session.ZlibRanges);
        Assert.True(drained);
        Assert.Equal([0, block, 2 * block], reads);
        reads.Clear();
        var reconnect = new Session(session.Host)
        {
            ZlibRanges = null,
            Metadata = session.Metadata,
            Range = request =>
            {
                reads.Add(request.Offset);
                Assert.True(request.AcceptZlib);
                return Compressed(request, bytes);
            },
        };
        var files = await cache.DownloadAsync(reconnect, inventory, _ => { }, default);
        Assert.Equal([block, 2 * block], reads);
        Assert.Equal(bytes, files[Entry.Name]);
    }
}
