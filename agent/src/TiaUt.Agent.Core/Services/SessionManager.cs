using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using TiaUt.Agent.Core.Abstractions;

namespace TiaUt.Agent.Core.Services;

public sealed class ManagedSession
{
    public required string SessionId { get; init; }
    public required IPlcInstanceHandle Handle { get; init; }
    public required string? VsmcSha256 { get; init; }
    public required string? WorkingDirectory { get; init; }
    public required IReadOnlyList<string> DbFilters { get; init; }
    public required bool IncludeNonHmiTags { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; set; }
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

public sealed record SessionCreateRequest(
    string? VsmcSha256,
    PlcCpuFamily CpuFamily,
    IReadOnlyList<string> DbFilters,
    bool IncludeNonHmiTags,
    int LeaseTtlSeconds,
    string? InstanceNameHint,
    string? AttachExistingInstance);

public sealed record SessionCreateResult(
    string SessionId,
    string InstanceName,
    PlcOperatingState State,
    int TagCount);

/// <summary>
/// Manages leased virtual PLC sessions (up to 16 concurrent PLCSIM Advanced instances)
/// and automatically reaps orphaned sessions whose heartbeat lease expires.
/// </summary>
public sealed class SessionManager : IAsyncDisposable
{
    private const int PlcsimHardMaxInstances = 16;

    private readonly IPlcDriver _driver;
    private readonly VsmcArtifactStore _artifactStore;
    private readonly string _sessionsRootDir;
    private readonly int _maxInstances;
    private readonly ILogger<SessionManager> _logger;
    private readonly ConcurrentDictionary<string, ManagedSession> _sessions = new();
    private readonly SemaphoreSlim _capacityLock = new(1, 1);
    private readonly Timer _watchdogTimer;

    public SessionManager(
        IPlcDriver driver,
        VsmcArtifactStore artifactStore,
        string sessionsRootDir,
        int maxInstances,
        ILogger<SessionManager> logger)
    {
        _driver = driver;
        _artifactStore = artifactStore;
        _sessionsRootDir = Path.GetFullPath(sessionsRootDir);
        _maxInstances = Math.Clamp(maxInstances, 1, PlcsimHardMaxInstances);
        _logger = logger;
        Directory.CreateDirectory(_sessionsRootDir);

        _watchdogTimer = new Timer(_ => _ = ReapExpiredSessionsAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public int MaxInstances => _maxInstances;
    public int ActiveSessionCount => _sessions.Count;

    public async Task<SessionCreateResult> CreateSessionAsync(
        SessionCreateRequest request,
        CancellationToken ct = default)
    {
        var sessionId = Guid.NewGuid().ToString("N")[..12];
        var ttlSeconds = Math.Clamp(request.LeaseTtlSeconds <= 0 ? 60 : request.LeaseTtlSeconds, 10, 3600);
        string? workingDir = null;

        await _capacityLock.WaitAsync(ct);
        try
        {
            if (_sessions.Count >= _maxInstances)
            {
                throw new InvalidOperationException(
                    $"Agent capacity reached ({_sessions.Count}/{_maxInstances} active sessions).");
            }

            if (string.IsNullOrWhiteSpace(request.AttachExistingInstance))
            {
                if (string.IsNullOrWhiteSpace(request.VsmcSha256))
                {
                    throw new ArgumentException("Either vsmc_sha256 or attach_existing_instance must be provided.");
                }

                workingDir = Path.Combine(_sessionsRootDir, $"sess-{sessionId}");
                _artifactStore.ExtractToCleanDirectory(request.VsmcSha256, workingDir);
            }

            var safeHint = string.IsNullOrWhiteSpace(request.InstanceNameHint)
                ? "TiaUt"
                : new string(request.InstanceNameHint.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
            if (safeHint.Length > 24)
            {
                safeHint = safeHint[..24];
            }

            var instanceName = string.IsNullOrWhiteSpace(request.AttachExistingInstance)
                ? $"{safeHint}_{sessionId}"
                : request.AttachExistingInstance.Trim();

            var options = new PlcInstanceOptions(
                InstanceName: instanceName,
                CpuFamily: request.CpuFamily,
                VsmcWorkingDirectory: workingDir,
                AttachExistingInstance: request.AttachExistingInstance,
                DbFilters: request.DbFilters,
                IncludeNonHmiTags: request.IncludeNonHmiTags);

            var handle = await _driver.AcquireInstanceAsync(options, ct);
            IReadOnlyList<PlcTagDescriptor> tags;
            try
            {
                tags = await handle.SyncTagListAsync(request.DbFilters, request.IncludeNonHmiTags, ct);
            }
            catch
            {
                await handle.DisposeAsync();
                CleanupDirectory(workingDir);
                throw;
            }

            var now = DateTimeOffset.UtcNow;
            var managed = new ManagedSession
            {
                SessionId = sessionId,
                Handle = handle,
                VsmcSha256 = request.VsmcSha256,
                WorkingDirectory = workingDir,
                DbFilters = request.DbFilters,
                IncludeNonHmiTags = request.IncludeNonHmiTags,
                CreatedAt = now,
                ExpiresAt = now.AddSeconds(ttlSeconds)
            };

            _sessions[sessionId] = managed;
            _logger.LogInformation(
                "Created session {SessionId} (instance={InstanceName}, cpu={Cpu}, tags={TagCount})",
                sessionId, handle.InstanceName, handle.CpuFamily, tags.Count);

            return new SessionCreateResult(sessionId, handle.InstanceName, handle.State, tags.Count);
        }
        catch
        {
            CleanupDirectory(workingDir);
            throw;
        }
        finally
        {
            _capacityLock.Release();
        }
    }

    public ManagedSession GetSession(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session '{sessionId}' does not exist or has expired.");
        }
        return session;
    }

    public DateTimeOffset ExtendLease(string sessionId, int extendTtlSeconds)
    {
        var session = GetSession(sessionId);
        var ttl = Math.Clamp(extendTtlSeconds <= 0 ? 60 : extendTtlSeconds, 10, 3600);
        session.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(ttl);
        return session.ExpiresAt;
    }

    public IReadOnlyList<ManagedSession> ListSessions() => _sessions.Values.ToList();

    public async Task<PlcStepOutcome> ResetSessionAsync(
        string sessionId,
        PlcResetMode mode,
        CancellationToken ct = default)
    {
        var session = GetSession(sessionId);
        await session.Gate.WaitAsync(ct);
        try
        {
            if (mode == PlcResetMode.None)
            {
                return new PlcStepOutcome(session.Handle.PlcTimeNs, session.Handle.CycleCount, session.Handle.State);
            }

            if (mode == PlcResetMode.SnapshotRestore &&
                !session.Handle.IsAttachedExternal &&
                !string.IsNullOrWhiteSpace(session.VsmcSha256) &&
                !string.IsNullOrWhiteSpace(session.WorkingDirectory))
            {
                await session.Handle.PowerOffForSnapshotRestoreAsync(ct);
                _artifactStore.ExtractToCleanDirectory(session.VsmcSha256, session.WorkingDirectory);
                await session.Handle.PowerOnAfterSnapshotRestoreAsync(
                    session.DbFilters, session.IncludeNonHmiTags, ct);
                return new PlcStepOutcome(session.Handle.PlcTimeNs, session.Handle.CycleCount, session.Handle.State);
            }

            return await session.Handle.ColdRestartAsync(ct);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task DestroySessionAsync(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
        {
            return;
        }

        await session.Gate.WaitAsync();
        try
        {
            await session.Handle.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while disposing session {SessionId}", sessionId);
        }
        finally
        {
            session.Gate.Release();
            session.Gate.Dispose();
            CleanupDirectory(session.WorkingDirectory);
            _logger.LogInformation("Destroyed session {SessionId}", sessionId);
        }
    }

    private async Task ReapExpiredSessionsAsync()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kvp in _sessions)
        {
            if (kvp.Value.ExpiresAt <= now)
            {
                _logger.LogWarning(
                    "Session {SessionId} (instance={Instance}) lease expired; reaping.",
                    kvp.Key, kvp.Value.Handle.InstanceName);
                await DestroySessionAsync(kvp.Key);
            }
        }
    }

    private static void CleanupDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup; Windows file locks may linger briefly after PowerOff.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _watchdogTimer.DisposeAsync();
        foreach (var id in _sessions.Keys.ToList())
        {
            await DestroySessionAsync(id);
        }
        _capacityLock.Dispose();
    }
}
