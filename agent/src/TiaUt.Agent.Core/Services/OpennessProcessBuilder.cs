using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TiaUt.Agent.Core.Abstractions;

namespace TiaUt.Agent.Core.Services;

/// <summary>
/// Disabled placeholder builder used when --enable-openness is not set on TiaUt.Agent.Host.
/// </summary>
public sealed class DisabledPlcBuilder : IPlcBuilder
{
    public bool IsEnabled => false;
    public IReadOnlyList<TemplateDescriptor> ListTemplates() => Array.Empty<TemplateDescriptor>();

    public async IAsyncEnumerable<BuildProgressEvent> BuildAsync(
        PlcBuildRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        yield return new BuildProgressEvent(
            Phase: "FAILED",
            Message: "TIA Portal Openness build service is disabled on this agent. Start TiaUt.Agent.Host with --enable-openness --template-dir <path>.",
            Diagnostics: [new BuildDiagnosticItem("ERROR", "", "Openness build service disabled.")],
            Success: false);
    }
}

/// <summary>
/// Deterministic cross-platform mock builder for Linux/CI end-to-end testing of BuildService.
/// </summary>
public sealed class MockPlcBuilder : IPlcBuilder
{
    private readonly VsmcArtifactStore _artifacts;
    private readonly BuildCacheStore _cache;

    public MockPlcBuilder(VsmcArtifactStore artifacts, BuildCacheStore cache)
    {
        _artifacts = artifacts;
        _cache = cache;
    }

    public bool IsEnabled => true;

    public IReadOnlyList<TemplateDescriptor> ListTemplates() =>
    [
        new TemplateDescriptor("mock_s7_1500", "mock_s7_1500.ap21", "V21"),
        new TemplateDescriptor("mock_s7_1200_g2", "mock_s7_1200_g2.ap21", "V21")
    ];

    public async IAsyncEnumerable<BuildProgressEvent> BuildAsync(
        PlcBuildRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!request.ForceRebuild)
        {
            var (hit, cachedSha, cachedSize) = _cache.TryGet(request.BuildKey);
            if (hit && cachedSha is not null)
            {
                yield return new BuildProgressEvent(
                    "DONE", $"Build cache hit ({cachedSha[..12]}...)", Array.Empty<BuildDiagnosticItem>(),
                    VsmcSha256: cachedSha, VsmcSizeBytes: cachedSize, CacheHit: true, Success: true);
                yield break;
            }
        }

        yield return new BuildProgressEvent("PREPARING", $"Preparing mock build for template '{request.TemplateId}'...", Array.Empty<BuildDiagnosticItem>());
        yield return new BuildProgressEvent("IMPORTING_SOURCES", $"Importing {request.Sources.Count} source file(s)...", Array.Empty<BuildDiagnosticItem>());
        yield return new BuildProgressEvent("COMPILING", "Compiling PLC software (mock)...", [new BuildDiagnosticItem("INFO", "PLC_1", "0 errors, 0 warnings (mock)")]);
        yield return new BuildProgressEvent("DOWNLOADING", "Downloading to mock PLCSIM Advanced instance...", Array.Empty<BuildDiagnosticItem>());

        var tempDir = Path.Combine(Path.GetTempPath(), $"tiaut-mockbuild-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "SIMATIC.S7S"));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "SIMATIC.S7S", "S7_JOB.S7S"), $"MOCK_BUILD_{request.BuildKey}", ct);
            var (sha, size) = await _artifacts.PackDirectoryToArtifactAsync(tempDir, ct);
            _cache.Put(request.BuildKey, sha);

            yield return new BuildProgressEvent(
                "DONE", "Mock VSMC build complete.", Array.Empty<BuildDiagnosticItem>(),
                VsmcSha256: sha, VsmcSizeBytes: size, CacheHit: false, Success: true);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
            }
        }
    }
}

/// <summary>
/// Orchestrates real Windows TIA Portal V20/V21 Openness builds by spawning the isolated
/// TiaUt.Builder.Openness.exe child worker against a disposable template copy and a temporary
/// PLCSIM Advanced V8.0 instance, then packing and caching the flushed VSMC directory.
/// </summary>
public sealed class OpennessProcessBuilder : IPlcBuilder
{
    private readonly IPlcDriver _driver;
    private readonly VsmcArtifactStore _artifacts;
    private readonly BuildCacheStore _cache;
    private readonly TemplateRegistry _templates;
    private readonly string _workerExecutable;
    private readonly string _buildsRootDir;
    private readonly string _communicationMode;
    private readonly string _downloadIp;
    private readonly string _downloadSubnetMask;
    private readonly bool _withUserInterface;
    private readonly ILogger<OpennessProcessBuilder> _logger;
    private readonly SemaphoreSlim _buildGate = new(1, 1);

    public OpennessProcessBuilder(
        IPlcDriver driver,
        VsmcArtifactStore artifacts,
        BuildCacheStore cache,
        TemplateRegistry templates,
        string workerExecutable,
        string buildsRootDir,
        ILogger<OpennessProcessBuilder> logger,
        string communicationMode = "tcpip",
        string downloadIp = "192.168.0.1",
        string downloadSubnetMask = "255.255.255.0",
        bool withUserInterface = false)
    {
        _driver = driver;
        _artifacts = artifacts;
        _cache = cache;
        _templates = templates;
        _workerExecutable = workerExecutable;
        _buildsRootDir = Path.GetFullPath(buildsRootDir);
        _communicationMode = communicationMode;
        _downloadIp = downloadIp;
        _downloadSubnetMask = downloadSubnetMask;
        _withUserInterface = withUserInterface;
        _logger = logger;
        Directory.CreateDirectory(_buildsRootDir);
    }

    public bool IsEnabled => true;

    public IReadOnlyList<TemplateDescriptor> ListTemplates() => _templates.ListTemplates();

    public async IAsyncEnumerable<BuildProgressEvent> BuildAsync(
        PlcBuildRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!request.ForceRebuild)
        {
            var (hit, cachedSha, cachedSize) = _cache.TryGet(request.BuildKey);
            if (hit && cachedSha is not null)
            {
                yield return new BuildProgressEvent(
                    "DONE",
                    $"Build cache hit ({cachedSha[..12]}...)",
                    Array.Empty<BuildDiagnosticItem>(),
                    VsmcSha256: cachedSha,
                    VsmcSizeBytes: cachedSize,
                    CacheHit: true,
                    Success: true);
                yield break;
            }
        }

        if (!File.Exists(_workerExecutable))
        {
            yield return new BuildProgressEvent(
                "FAILED",
                $"Openness worker executable not found at '{_workerExecutable}'. Build TiaUt.Builder.Openness or pass --openness-worker <path>.",
                [new BuildDiagnosticItem("ERROR", "", "Missing TiaUt.Builder.Openness.exe")],
                Success: false);
            yield break;
        }

        TemplateDescriptor? template = null;
        string? resolveError = null;
        try
        {
            template = _templates.Resolve(request.TemplateId);
        }
        catch (Exception ex)
        {
            resolveError = ex.Message;
        }

        if (template is null)
        {
            var err = resolveError ?? $"Template '{request.TemplateId}' could not be resolved.";
            yield return new BuildProgressEvent(
                "FAILED", err, [new BuildDiagnosticItem("ERROR", "", err)], Success: false);
            yield break;
        }

        await _buildGate.WaitAsync(ct);
        var buildId = Guid.NewGuid().ToString("N")[..10];
        var workRoot = Path.Combine(_buildsRootDir, $"build-{buildId}");
        var projectCopyDir = Path.Combine(workRoot, "project");
        var sourcesDir = Path.Combine(workRoot, "sources");
        var vsmcOutDir = Path.Combine(workRoot, "vsmc");
        var manifestPath = Path.Combine(workRoot, "job.json");

        try
        {
            yield return new BuildProgressEvent(
                "PREPARING",
                $"Copying template '{template.TemplateId}' ({template.TiaVersion}) to isolated build workspace...",
                Array.Empty<BuildDiagnosticItem>());

            Directory.CreateDirectory(sourcesDir);
            Directory.CreateDirectory(vsmcOutDir);
            var templateSourceDir = Path.GetDirectoryName(template.ProjectFilePath)!;
            CopyDirectoryRecursive(templateSourceDir, projectCopyDir);
            var copiedProjectFile = Path.Combine(projectCopyDir, Path.GetFileName(template.ProjectFilePath));

            var orderedSources = request.Sources
                .OrderBy(s => s.ImportOrder)
                .ThenBy(s => GetExtensionOrder(s.Filename))
                .ThenBy(s => s.Filename, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sourcePaths = new List<string>(orderedSources.Count);
            foreach (var src in orderedSources)
            {
                var safeName = Path.GetFileName(src.Filename);
                var destPath = Path.Combine(sourcesDir, safeName);
                await File.WriteAllBytesAsync(destPath, src.Content, ct);
                sourcePaths.Add(destPath);
            }

            yield return new BuildProgressEvent(
                "BOOTING_PLCSIM",
                $"Starting temporary {request.CpuFamily} PLCSIM Advanced V8.0 target ({_communicationMode}, ip={_downloadIp})...",
                Array.Empty<BuildDiagnosticItem>());

            var plcsimInstanceName = $"TiaUtBuild_{buildId}";
            var workerSucceeded = false;
            var workerEmittedFailure = false;
            var allDiagnostics = new List<BuildDiagnosticItem>();
            string? failureMessage = null;

            await using (await _driver.AcquireDownloadTargetAsync(
                request.CpuFamily,
                plcsimInstanceName,
                vsmcOutDir,
                _communicationMode,
                _downloadIp,
                _downloadSubnetMask,
                ct))
            {
                var jobPayload = new
                {
                    ProjectFile = copiedProjectFile,
                    PlcName = request.PlcName ?? string.Empty,
                    SourceFiles = sourcePaths,
                    PlcsimInstanceName = plcsimInstanceName,
                    CommunicationMode = _communicationMode,
                    TargetIp = _downloadIp,
                    WithUserInterface = _withUserInterface
                };
                await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(jobPayload), ct);

                var psi = new ProcessStartInfo
                {
                    FileName = _workerExecutable,
                    Arguments = $"--manifest \"{manifestPath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi)
                    ?? throw new InvalidOperationException($"Failed to launch '{_workerExecutable}'.");

                // Drain stderr asynchronously via event so inherited pipe handles in Siemens child
                // processes (e.g., Siemens.Automation.Portal.exe) can never cause ReadToEndAsync to hang.
                var stderrBuffer = new System.Text.StringBuilder();
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        lock (stderrBuffer)
                        {
                            stderrBuffer.AppendLine(e.Data);
                        }
                    }
                };
                proc.BeginErrorReadLine();

                var workerSignaledDone = false;
                try
                {
                    while (true)
                    {
                        var line = await proc.StandardOutput.ReadLineAsync(ct);
                        if (line is null)
                        {
                            break;
                        }
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        var ev = TryParseWorkerEvent(line);
                        if (ev is not null)
                        {
                            allDiagnostics.AddRange(ev.Diagnostics);
                            if (ev.Phase == "WORKER_DONE")
                            {
                                workerSignaledDone = true;
                                break;
                            }
                            if (ev.Phase == "FAILED")
                            {
                                failureMessage = ev.Message;
                                workerEmittedFailure = true;
                                yield return ev;
                                break;
                            }
                            yield return ev;
                        }
                        else
                        {
                            _logger.LogInformation("[OpennessWorker] {Line}", line);
                        }
                    }
                }
                finally
                {
                    if (!proc.HasExited)
                    {
                        try
                        {
                            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                            await proc.WaitForExitAsync(exitCts.Token);
                        }
                        catch
                        {
                            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                        }
                    }
                }

                string stderr;
                lock (stderrBuffer)
                {
                    stderr = stderrBuffer.ToString();
                }
                workerSucceeded = (workerSignaledDone || (proc.HasExited && proc.ExitCode == 0)) && failureMessage is null;

                if (!workerSucceeded && failureMessage is null)
                {
                    var code = proc.HasExited ? proc.ExitCode : -1;
                    failureMessage = string.IsNullOrWhiteSpace(stderr)
                        ? $"TiaUt.Builder.Openness exited with code {code}."
                        : stderr.Trim();
                }
            } // DisposeAsync powers off PLCSIM Advanced V8.0 and flushes the Virtual SIMATIC Memory Card!

            if (!workerSucceeded)
            {
                if (!workerEmittedFailure)
                {
                    yield return new BuildProgressEvent(
                        "FAILED",
                        failureMessage ?? "TIA Openness build failed.",
                        allDiagnostics,
                        Success: false);
                }
                yield break;
            }

            yield return new BuildProgressEvent(
                "PACKING_VSMC",
                "Flushed PLCSIM Advanced VSMC; packing & caching SHA-256 artifact...",
                Array.Empty<BuildDiagnosticItem>());

            var (sha256, sizeBytes) = await _artifacts.PackDirectoryToArtifactAsync(vsmcOutDir, ct);
            _cache.Put(request.BuildKey, sha256);

            yield return new BuildProgressEvent(
                "DONE",
                $"Build succeeded: VSMC {sha256[..12]}... ({sizeBytes / 1024.0:F1} KB)",
                allDiagnostics,
                VsmcSha256: sha256,
                VsmcSizeBytes: sizeBytes,
                CacheHit: false,
                Success: true);
        }
        finally
        {
            _buildGate.Release();
            if (Directory.Exists(workRoot))
            {
                try { Directory.Delete(workRoot, recursive: true); } catch { /* best-effort cleanup */ }
            }
        }
    }

    private static int GetExtensionOrder(string filename) =>
        Path.GetExtension(filename).ToLowerInvariant() switch
        {
            ".udt" => 0,
            ".db" => 1,
            ".scl" => 2,
            _ => 3
        };

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(destinationDir, Path.GetFileName(sub)));
        }
    }

    private static BuildProgressEvent? TryParseWorkerEvent(string jsonLine)
    {
        if (!jsonLine.TrimStart().StartsWith('{'))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            var phase = root.TryGetProperty("phase", out var p) ? p.GetString() ?? "PREPARING" : "PREPARING";
            var msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            var diags = new List<BuildDiagnosticItem>();
            if (root.TryGetProperty("diagnostics", out var dArr) && dArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dArr.EnumerateArray())
                {
                    diags.Add(new BuildDiagnosticItem(
                        item.TryGetProperty("severity", out var s) ? s.GetString() ?? "INFO" : "INFO",
                        item.TryGetProperty("block", out var b) ? b.GetString() ?? "" : "",
                        item.TryGetProperty("message", out var dm) ? dm.GetString() ?? "" : ""));
                }
            }
            return new BuildProgressEvent(phase, msg, diags);
        }
        catch
        {
            return null;
        }
    }
}
