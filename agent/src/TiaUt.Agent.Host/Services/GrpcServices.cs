using System.Runtime.InteropServices;
using System.Security.Principal;
using Google.Protobuf;
using Grpc.Core;
using TiaUt.Agent.Core.Abstractions;
using TiaUt.Agent.Core.Services;
using TiaUt.Proto.V1;

namespace TiaUt.Agent.Host.Services;

public sealed class ArtifactGrpcService : ArtifactService.ArtifactServiceBase
{
    private readonly VsmcArtifactStore _store;

    public ArtifactGrpcService(VsmcArtifactStore store) => _store = store;

    public override Task<HasArtifactResponse> HasArtifact(HasArtifactRequest request, ServerCallContext context)
    {
        try
        {
            var (exists, size) = _store.TryGetArtifact(request.Sha256);
            return Task.FromResult(new HasArtifactResponse { Exists = exists, SizeBytes = size });
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
    }

    public override async Task<UploadArtifactResponse> UploadArtifact(
        IAsyncStreamReader<UploadArtifactChunk> requestStream,
        ServerCallContext context)
    {
        try
        {
            string expectedSha = string.Empty;
            var chunks = new List<ReadOnlyMemory<byte>>();
            await foreach (var chunk in requestStream.ReadAllAsync(context.CancellationToken))
            {
                if (string.IsNullOrWhiteSpace(expectedSha) && !string.IsNullOrWhiteSpace(chunk.Sha256))
                {
                    expectedSha = chunk.Sha256;
                }
                if (!chunk.Data.IsEmpty)
                {
                    chunks.Add(chunk.Data.Memory);
                }
            }

            var (sha256, size) = await _store.SaveArtifactStreamAsync(
                expectedSha,
                ToAsyncEnumerable(chunks),
                context.CancellationToken);

            return new UploadArtifactResponse { Sha256 = sha256, SizeBytes = size };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
    }

    public override async Task DownloadArtifact(
        DownloadArtifactRequest request,
        IServerStreamWriter<DownloadArtifactChunk> responseStream,
        ServerCallContext context)
    {
        try
        {
            await using var fs = _store.OpenArtifactReadStream(request.Sha256);
            var buffer = new byte[256 * 1024];
            int read;
            while ((read = await fs.ReadAsync(buffer, context.CancellationToken)) > 0)
            {
                await responseStream.WriteAsync(
                    new DownloadArtifactChunk { Data = ByteString.CopyFrom(buffer, 0, read) },
                    context.CancellationToken);
            }
        }
        catch (FileNotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ToAsyncEnumerable(IEnumerable<ReadOnlyMemory<byte>> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
        await Task.CompletedTask;
    }
}

public sealed class SessionGrpcService : SessionService.SessionServiceBase
{
    private const string AgentVersion = "0.2.1";
    private readonly SessionManager _sessions;
    private readonly IPlcDriver _driver;

    public SessionGrpcService(SessionManager sessions, IPlcDriver driver)
    {
        _sessions = sessions;
        _driver = driver;
    }

    public override Task<GetAgentInfoResponse> GetAgentInfo(GetAgentInfoRequest request, ServerCallContext context)
    {
        var diag = _driver.GetDiagnosticInfo();
        var isElevated = false;
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            isElevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        var response = new GetAgentInfoResponse
        {
            AgentVersion = AgentVersion,
            DriverName = diag.DriverName,
            PlcsimApiVersion = diag.ApiVersion,
            OsDescription = RuntimeInformation.OSDescription,
            MaxInstances = _sessions.MaxInstances,
            ActiveSessions = _sessions.ActiveSessionCount,
            IsElevated = isElevated
        };
        response.Warnings.AddRange(diag.Warnings);
        return Task.FromResult(response);
    }

    public override async Task<CreateSessionResponse> CreateSession(CreateSessionRequest request, ServerCallContext context)
    {
        try
        {
            var cpu = request.CpuType switch
            {
                CpuType.S71200G2 => PlcCpuFamily.S7_1200_G2,
                _ => PlcCpuFamily.S7_1500
            };

            var result = await _sessions.CreateSessionAsync(
                new SessionCreateRequest(
                    VsmcSha256: request.VsmcSha256,
                    CpuFamily: cpu,
                    DbFilters: request.DbFilters.ToList(),
                    IncludeNonHmiTags: request.IncludeNonHmiTags,
                    LeaseTtlSeconds: request.LeaseTtlSeconds,
                    InstanceNameHint: request.InstanceNameHint,
                    AttachExistingInstance: request.AttachExistingInstance),
                context.CancellationToken);

            return new CreateSessionResponse
            {
                SessionId = result.SessionId,
                InstanceName = result.InstanceName,
                State = ProtoMapper.ToProto(result.State),
                TagCount = result.TagCount
            };
        }
        catch (FileNotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
    }

    public override async Task<ResetSessionResponse> ResetSession(ResetSessionRequest request, ServerCallContext context)
    {
        try
        {
            var mode = request.Mode switch
            {
                ResetMode.SnapshotRestore => PlcResetMode.SnapshotRestore,
                ResetMode.None => PlcResetMode.None,
                _ => PlcResetMode.ColdRestart
            };

            var outcome = await _sessions.ResetSessionAsync(request.SessionId, mode, context.CancellationToken);
            return new ResetSessionResponse
            {
                State = ProtoMapper.ToProto(outcome.State),
                PlcTimeNs = outcome.PlcTimeNs,
                CycleCount = outcome.CycleCount
            };
        }
        catch (KeyNotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
    }

    public override async Task<DestroySessionResponse> DestroySession(DestroySessionRequest request, ServerCallContext context)
    {
        await _sessions.DestroySessionAsync(request.SessionId);
        return new DestroySessionResponse();
    }

    public override Task<HeartbeatResponse> Heartbeat(HeartbeatRequest request, ServerCallContext context)
    {
        try
        {
            var exp = _sessions.ExtendLease(request.SessionId, request.ExtendTtlSeconds);
            return Task.FromResult(new HeartbeatResponse { ExpiresAtUnixMs = exp.ToUnixTimeMilliseconds() });
        }
        catch (KeyNotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
    }

    public override Task<ListSessionsResponse> ListSessions(ListSessionsRequest request, ServerCallContext context)
    {
        var resp = new ListSessionsResponse();
        foreach (var s in _sessions.ListSessions())
        {
            resp.Sessions.Add(new SessionSummary
            {
                SessionId = s.SessionId,
                InstanceName = s.Handle.InstanceName,
                CpuType = s.Handle.CpuFamily == PlcCpuFamily.S7_1200_G2 ? CpuType.S71200G2 : CpuType.S71500,
                State = ProtoMapper.ToProto(s.Handle.State),
                CreatedAtUnixMs = s.CreatedAt.ToUnixTimeMilliseconds(),
                ExpiresAtUnixMs = s.ExpiresAt.ToUnixTimeMilliseconds()
            });
        }
        return Task.FromResult(resp);
    }
}

public sealed class SimulationGrpcService : SimulationService.SimulationServiceBase
{
    private readonly SessionManager _sessions;

    public SimulationGrpcService(SessionManager sessions) => _sessions = sessions;

    public override async Task<SyncTagsResponse> SyncTags(SyncTagsRequest request, ServerCallContext context)
    {
        var session = RequireSession(request.SessionId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            var tags = await session.Handle.SyncTagListAsync(
                request.DbFilters.ToList(),
                request.IncludeNonHmiTags,
                context.CancellationToken);

            var resp = new SyncTagsResponse { TagCount = tags.Count };
            if (request.ReturnDescriptors)
            {
                foreach (var t in tags)
                {
                    resp.Tags.Add(new TagDescriptor { Path = t.Path, DataType = t.DataType, Area = t.Area });
                }
            }
            return resp;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public override async Task<ReadTagsResponse> ReadTags(ReadTagsRequest request, ServerCallContext context)
    {
        var session = RequireSession(request.SessionId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            var reads = await session.Handle.ReadTagsAsync(request.Paths.ToList(), context.CancellationToken);
            var resp = new ReadTagsResponse
            {
                PlcTimeNs = session.Handle.PlcTimeNs,
                CycleCount = session.Handle.CycleCount
            };
            resp.Values.AddRange(reads.Select(ProtoMapper.ToProto));
            return resp;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public override async Task<WriteTagsResponse> WriteTags(WriteTagsRequest request, ServerCallContext context)
    {
        var session = RequireSession(request.SessionId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            var writes = request.Writes.Select(w => (w.Path, ProtoMapper.FromProto(w.Value))).ToList();
            await session.Handle.WriteTagsAsync(writes, context.CancellationToken);
            return new WriteTagsResponse();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public override async Task<StepResult> StepCycles(StepCyclesRequest request, ServerCallContext context)
    {
        var session = RequireSession(request.SessionId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            var outcome = await session.Handle.StepCyclesAsync(request.Cycles, context.CancellationToken);
            return new StepResult
            {
                PlcTimeNs = outcome.PlcTimeNs,
                CycleCount = outcome.CycleCount,
                State = ProtoMapper.ToProto(outcome.State)
            };
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public override async Task<StepResult> AdvanceTime(AdvanceTimeRequest request, ServerCallContext context)
    {
        var session = RequireSession(request.SessionId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            var outcome = await session.Handle.AdvanceTimeAsync(
                request.DurationNs,
                request.ScaleFactor,
                context.CancellationToken);

            return new StepResult
            {
                PlcTimeNs = outcome.PlcTimeNs,
                CycleCount = outcome.CycleCount,
                State = ProtoMapper.ToProto(outcome.State)
            };
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public override async Task<ExecuteStepResponse> ExecuteStep(ExecuteStepRequest request, ServerCallContext context)
    {
        var session = RequireSession(request.SessionId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            if (request.Writes.Count > 0)
            {
                var writes = request.Writes.Select(w => (w.Path, ProtoMapper.FromProto(w.Value))).ToList();
                await session.Handle.WriteTagsAsync(writes, context.CancellationToken);
            }

            PlcStepOutcome outcome = request.AdvanceCase switch
            {
                ExecuteStepRequest.AdvanceOneofCase.Cycles =>
                    await session.Handle.StepCyclesAsync(request.Cycles, context.CancellationToken),
                ExecuteStepRequest.AdvanceOneofCase.DurationNs =>
                    await session.Handle.AdvanceTimeAsync(request.DurationNs, request.ScaleFactor, context.CancellationToken),
                _ => new PlcStepOutcome(session.Handle.PlcTimeNs, session.Handle.CycleCount, session.Handle.State)
            };

            var resp = new ExecuteStepResponse
            {
                PlcTimeNs = outcome.PlcTimeNs,
                CycleCount = outcome.CycleCount,
                State = ProtoMapper.ToProto(outcome.State)
            };

            if (request.ReadPaths.Count > 0)
            {
                var reads = await session.Handle.ReadTagsAsync(request.ReadPaths.ToList(), context.CancellationToken);
                resp.Values.AddRange(reads.Select(ProtoMapper.ToProto));
            }

            return resp;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private ManagedSession RequireSession(string sessionId)
    {
        try
        {
            return _sessions.GetSession(sessionId);
        }
        catch (KeyNotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
    }
}

internal static class ProtoMapper
{
    public static OperatingState ToProto(PlcOperatingState s) => s switch
    {
        PlcOperatingState.Off => OperatingState.Off,
        PlcOperatingState.Booting => OperatingState.Booting,
        PlcOperatingState.Stop => OperatingState.Stop,
        PlcOperatingState.Startup => OperatingState.Startup,
        PlcOperatingState.Run => OperatingState.Run,
        PlcOperatingState.Freeze => OperatingState.Freeze,
        _ => OperatingState.Unspecified
    };

    public static TagRead ToProto(PlcTagReadResult r)
    {
        var tr = new TagRead { Path = r.Path, Error = r.Error ?? string.Empty };
        if (r.Value is not null)
        {
            tr.Value = ToProto(r.Value);
        }
        return tr;
    }

    public static PlcValue ToProto(PlcScalarValue v)
    {
        var pv = new PlcValue { IecTypeHint = v.IecTypeHint ?? string.Empty };
        switch (v.Kind)
        {
            case PlcScalarKind.Bool: pv.BoolVal = Convert.ToBoolean(v.RawValue); break;
            case PlcScalarKind.Int64: pv.IntVal = Convert.ToInt64(v.RawValue); break;
            case PlcScalarKind.UInt64: pv.UintVal = Convert.ToUInt64(v.RawValue); break;
            case PlcScalarKind.Double: pv.FloatVal = Convert.ToDouble(v.RawValue); break;
            case PlcScalarKind.DurationNs: pv.DurationNs = Convert.ToInt64(v.RawValue); break;
            case PlcScalarKind.String: pv.StringVal = Convert.ToString(v.RawValue) ?? string.Empty; break;
            case PlcScalarKind.Bytes: pv.RawBytes = ByteString.CopyFrom((byte[])v.RawValue); break;
        }
        return pv;
    }

    public static PlcScalarValue FromProto(PlcValue pv)
    {
        var hint = string.IsNullOrWhiteSpace(pv.IecTypeHint) ? null : pv.IecTypeHint;
        return pv.ValueCase switch
        {
            PlcValue.ValueOneofCase.BoolVal => PlcScalarValue.FromBool(pv.BoolVal, hint),
            PlcValue.ValueOneofCase.IntVal => PlcScalarValue.FromInt64(pv.IntVal, hint),
            PlcValue.ValueOneofCase.UintVal => PlcScalarValue.FromUInt64(pv.UintVal, hint),
            PlcValue.ValueOneofCase.FloatVal => PlcScalarValue.FromDouble(pv.FloatVal, hint),
            PlcValue.ValueOneofCase.DurationNs => PlcScalarValue.FromDurationNs(pv.DurationNs, hint),
            PlcValue.ValueOneofCase.StringVal => PlcScalarValue.FromString(pv.StringVal, hint),
            PlcValue.ValueOneofCase.RawBytes => PlcScalarValue.FromBytes(pv.RawBytes.ToByteArray(), hint),
            _ => throw new ArgumentException("PlcValue has no value set.")
        };
    }

    public static BuildPhase ToBuildPhase(string phase) => phase.ToUpperInvariant() switch
    {
        "PREPARING" => BuildPhase.Preparing,
        "BOOTING_PLCSIM" => BuildPhase.BootingPlcsim,
        "OPENING_TIA" => BuildPhase.OpeningTia,
        "IMPORTING_SOURCES" => BuildPhase.ImportingSources,
        "COMPILING" => BuildPhase.Compiling,
        "DOWNLOADING" => BuildPhase.Downloading,
        "PACKING_VSMC" => BuildPhase.PackingVsmc,
        "DONE" => BuildPhase.Done,
        "FAILED" => BuildPhase.Failed,
        _ => BuildPhase.Unspecified
    };

    public static DiagnosticSeverity ToDiagnosticSeverity(string sev) => sev.ToUpperInvariant() switch
    {
        "ERROR" => DiagnosticSeverity.Error,
        "WARNING" => DiagnosticSeverity.Warning,
        "INFO" => DiagnosticSeverity.Info,
        _ => DiagnosticSeverity.Unspecified
    };
}

public sealed class BuildGrpcService : BuildService.BuildServiceBase
{
    private readonly IPlcBuilder _builder;
    private readonly BuildCacheStore _cache;

    public BuildGrpcService(IPlcBuilder builder, BuildCacheStore cache)
    {
        _builder = builder;
        _cache = cache;
    }

    public override Task<ListTemplatesResponse> ListTemplates(ListTemplatesRequest request, ServerCallContext context)
    {
        var resp = new ListTemplatesResponse { OpennessEnabled = _builder.IsEnabled };
        foreach (var t in _builder.ListTemplates())
        {
            resp.Templates.Add(new TemplateInfo
            {
                TemplateId = t.TemplateId,
                Filename = Path.GetFileName(t.ProjectFilePath),
                TiaVersion = t.TiaVersion
            });
        }
        return Task.FromResult(resp);
    }

    public override Task<CheckBuildCacheResponse> CheckBuildCache(CheckBuildCacheRequest request, ServerCallContext context)
    {
        var (hit, sha, size) = _cache.TryGet(request.BuildKey);
        return Task.FromResult(new CheckBuildCacheResponse
        {
            Hit = hit,
            VsmcSha256 = sha ?? string.Empty,
            SizeBytes = size
        });
    }

    public override async Task BuildVsmc(
        BuildVsmcRequest request,
        IServerStreamWriter<BuildEvent> responseStream,
        ServerCallContext context)
    {
        var cpu = request.CpuType == CpuType.S71200G2 ? PlcCpuFamily.S7_1200_G2 : PlcCpuFamily.S7_1500;
        var sources = request.Sources
            .Select(s => new BuildSourceItem(s.Filename, s.Content.ToByteArray(), s.ImportOrder))
            .ToList();

        var buildReq = new PlcBuildRequest(
            BuildKey: request.BuildKey,
            CpuFamily: cpu,
            TemplateId: request.TemplateId,
            PlcName: string.IsNullOrWhiteSpace(request.PlcName) ? null : request.PlcName,
            Sources: sources,
            ForceRebuild: request.ForceRebuild);

        await foreach (var ev in _builder.BuildAsync(buildReq, context.CancellationToken))
        {
            var protoEv = new BuildEvent
            {
                Phase = ProtoMapper.ToBuildPhase(ev.Phase),
                Message = ev.Message,
                VsmcSha256 = ev.VsmcSha256 ?? string.Empty,
                VsmcSizeBytes = ev.VsmcSizeBytes,
                CacheHit = ev.CacheHit,
                Success = ev.Success
            };
            foreach (var d in ev.Diagnostics)
            {
                protoEv.Diagnostics.Add(new BuildDiagnostic
                {
                    Severity = ProtoMapper.ToDiagnosticSeverity(d.Severity),
                    BlockName = d.BlockName,
                    Message = d.Message
                });
            }
            await responseStream.WriteAsync(protoEv, context.CancellationToken);
        }
    }
}
