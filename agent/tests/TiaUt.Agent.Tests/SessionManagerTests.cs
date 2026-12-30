using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using TiaUt.Agent.Core.Abstractions;
using TiaUt.Agent.Core.Services;
using TiaUt.Agent.Driver.Mock;
using Xunit;

namespace TiaUt.Agent.Tests;

public sealed class SessionManagerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"tiaut-test-{Guid.NewGuid():N}");

    public SessionManagerTests() => Directory.CreateDirectory(_tempRoot);

    [Fact]
    public async Task CreateStepResetDestroy_WorksEndToEndWithVsmc()
    {
        var store = new VsmcArtifactStore(Path.Combine(_tempRoot, "artifacts"), NullLogger<VsmcArtifactStore>.Instance);
        await using var manager = new SessionManager(
            new MockPlcDriver(),
            store,
            Path.Combine(_tempRoot, "sessions"),
            maxInstances: 4,
            NullLogger<SessionManager>.Instance);

        var (zipBytes, sha) = CreateDemoVsmcZip();
        await store.SaveArtifactStreamAsync(sha, SingleChunk(zipBytes));

        var created = await manager.CreateSessionAsync(new SessionCreateRequest(
            VsmcSha256: sha,
            CpuFamily: PlcCpuFamily.S7_1500,
            DbFilters: ["InstValve"],
            IncludeNonHmiTags: true,
            LeaseTtlSeconds: 60,
            InstanceNameHint: "ValveTest",
            AttachExistingInstance: null));

        var session = manager.GetSession(created.SessionId);
        await session.Handle.WriteTagsAsync([
            ("\"InstValve\".openCmd", PlcScalarValue.FromBool(true)),
            ("\"InstValve\".openedFeedback", PlcScalarValue.FromBool(false))
        ]);

        await session.Handle.AdvanceTimeAsync(5_000_000_000L);
        var reads = await session.Handle.ReadTagsAsync(["\"InstValve\".faultActive"]);
        Assert.True((bool)reads[0].Value!.RawValue);

        await manager.ResetSessionAsync(created.SessionId, PlcResetMode.SnapshotRestore);
        var afterReset = await session.Handle.ReadTagsAsync(["\"InstValve\".faultActive"]);
        Assert.False((bool)afterReset[0].Value!.RawValue);

        await manager.DestroySessionAsync(created.SessionId);
        Assert.Equal(0, manager.ActiveSessionCount);
    }

    private static (byte[] Bytes, string Sha256) CreateDemoVsmcZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("SIMATIC.S7S/S7_JOB.S7S");
            using var w = new StreamWriter(entry.Open());
            w.Write("DEMO_VSMC");
        }
        var bytes = ms.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return (bytes, sha);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> SingleChunk(byte[] bytes)
    {
        yield return bytes;
        await Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
