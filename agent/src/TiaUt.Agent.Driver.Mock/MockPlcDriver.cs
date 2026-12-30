using System.Collections.Concurrent;
using System.Text.Json;
using TiaUt.Agent.Core.Abstractions;

namespace TiaUt.Agent.Driver.Mock;

/// <summary>
/// Cross-platform deterministic mock PLC driver for Linux/Windows CI development and unit tests.
/// Optionally loads initial tag definitions from a `mock_plc.json` inside the VSMC archive and
/// executes a built-in deterministic valve/timer behavior so sample suites work out-of-the-box.
/// </summary>
public sealed class MockPlcDriver : IPlcDriver
{
    public DriverDiagnosticInfo GetDiagnosticInfo() =>
        new(
            DriverName: "mock",
            ApiVersion: "mock-1.0",
            Warnings: ["Running with MockPlcDriver (no PLCSIM Advanced attached)."]);

    public Task<IPlcInstanceHandle> AcquireInstanceAsync(
        PlcInstanceOptions options,
        CancellationToken ct = default)
    {
        var handle = new MockPlcInstanceHandle(options);
        return Task.FromResult<IPlcInstanceHandle>(handle);
    }

    public Task<IAsyncDisposable> AcquireDownloadTargetAsync(
        PlcCpuFamily cpuFamily,
        string instanceName,
        string vsmcOutputDir,
        string communicationMode = "tcpip",
        string? ipAddress = null,
        string? subnetMask = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.Combine(vsmcOutputDir, "SIMATIC.S7S"));
        return Task.FromResult<IAsyncDisposable>(new NoOpDisposable());
    }

    private sealed class NoOpDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class MockPlcInstanceHandle : IPlcInstanceHandle
{
    private const long DefaultScanCycleNs = 10_000_000; // 10 ms per scan cycle
    private readonly ConcurrentDictionary<string, PlcScalarValue> _tags = new(StringComparer.Ordinal);
    private readonly string? _workingDir;
    private long _valveTimeoutAccumNs;

    public MockPlcInstanceHandle(PlcInstanceOptions options)
    {
        InstanceName = options.InstanceName;
        CpuFamily = options.CpuFamily;
        IsAttachedExternal = !string.IsNullOrWhiteSpace(options.AttachExistingInstance);
        _workingDir = options.VsmcWorkingDirectory;
        State = PlcOperatingState.Run;
        LoadInitialState();
    }

    public string InstanceName { get; }
    public PlcCpuFamily CpuFamily { get; }
    public PlcOperatingState State { get; private set; }
    public long PlcTimeNs { get; private set; }
    public long CycleCount { get; private set; }
    public bool IsAttachedExternal { get; }

    public Task<IReadOnlyList<PlcTagDescriptor>> SyncTagListAsync(
        IReadOnlyList<string> dbFilters,
        bool includeNonHmiTags,
        CancellationToken ct = default)
    {
        IReadOnlyList<PlcTagDescriptor> list = _tags
            .Where(kvp => dbFilters.Count == 0 || dbFilters.Any(db =>
                kvp.Key.Contains($"\"{db}\"", StringComparison.OrdinalIgnoreCase) ||
                kvp.Key.StartsWith($"{db}.", StringComparison.OrdinalIgnoreCase)))
            .Select(kvp => new PlcTagDescriptor(kvp.Key, kvp.Value.IecTypeHint ?? kvp.Value.Kind.ToString(), "DB"))
            .ToList();

        return Task.FromResult(list);
    }

    public Task<IReadOnlyList<PlcTagReadResult>> ReadTagsAsync(
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        var results = new List<PlcTagReadResult>(paths.Count);
        foreach (var path in paths)
        {
            if (_tags.TryGetValue(path, out var value))
            {
                results.Add(new PlcTagReadResult(path, value));
            }
            else
            {
                results.Add(new PlcTagReadResult(path, null, $"Tag '{path}' does not exist in mock PLC."));
            }
        }
        return Task.FromResult<IReadOnlyList<PlcTagReadResult>>(results);
    }

    public Task WriteTagsAsync(
        IReadOnlyList<(string Path, PlcScalarValue Value)> writes,
        CancellationToken ct = default)
    {
        foreach (var (path, value) in writes)
        {
            _tags[path] = value;
        }
        return Task.CompletedTask;
    }

    public Task<PlcStepOutcome> StepCyclesAsync(int cycles, CancellationToken ct = default)
    {
        if (cycles < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cycles), "Cycle count must be non-negative.");
        }

        for (var i = 0; i < cycles; i++)
        {
            ExecuteScan(DefaultScanCycleNs);
        }

        return Task.FromResult(new PlcStepOutcome(PlcTimeNs, CycleCount, State));
    }

    public Task<PlcStepOutcome> AdvanceTimeAsync(
        long durationNs,
        double scaleFactor = 0.0,
        CancellationToken ct = default)
    {
        if (durationNs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationNs), "Duration must be non-negative.");
        }

        var remaining = durationNs;
        while (remaining > 0)
        {
            var step = Math.Min(remaining, DefaultScanCycleNs);
            ExecuteScan(step);
            remaining -= step;
        }

        return Task.FromResult(new PlcStepOutcome(PlcTimeNs, CycleCount, State));
    }

    public Task<PlcStepOutcome> ColdRestartAsync(CancellationToken ct = default)
    {
        PlcTimeNs = 0;
        CycleCount = 0;
        _valveTimeoutAccumNs = 0;
        LoadInitialState();
        State = PlcOperatingState.Run;
        return Task.FromResult(new PlcStepOutcome(PlcTimeNs, CycleCount, State));
    }

    public Task PowerOffForSnapshotRestoreAsync(CancellationToken ct = default)
    {
        State = PlcOperatingState.Off;
        return Task.CompletedTask;
    }

    public Task PowerOnAfterSnapshotRestoreAsync(
        IReadOnlyList<string> dbFilters,
        bool includeNonHmiTags,
        CancellationToken ct = default)
    {
        PlcTimeNs = 0;
        CycleCount = 0;
        _valveTimeoutAccumNs = 0;
        LoadInitialState();
        State = PlcOperatingState.Run;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        State = PlcOperatingState.Off;
        return ValueTask.CompletedTask;
    }

    private void LoadInitialState()
    {
        _tags.Clear();

        // Default demo valve tags (matches examples/valve_control)
        _tags["\"InstValve\".openCmd"] = PlcScalarValue.FromBool(false);
        _tags["\"InstValve\".openedFeedback"] = PlcScalarValue.FromBool(false);
        _tags["\"InstValve\".resetCmd"] = PlcScalarValue.FromBool(false);
        _tags["\"InstValve\".timeoutMs"] = PlcScalarValue.FromInt64(5000, "DINT");
        _tags["\"InstValve\".valveOutput"] = PlcScalarValue.FromBool(false);
        _tags["\"InstValve\".faultActive"] = PlcScalarValue.FromBool(false);
        _tags["\"InstValve\".position"] = PlcScalarValue.FromDouble(0.0, "REAL");
        _tags["\"InstValve\".cycleCounter"] = PlcScalarValue.FromInt64(0, "DINT");

        if (!string.IsNullOrWhiteSpace(_workingDir))
        {
            var manifestPath = Path.Combine(_workingDir, "mock_plc.json");
            if (File.Exists(manifestPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (doc.RootElement.TryGetProperty("tags", out var tagsObj) &&
                    tagsObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in tagsObj.EnumerateObject())
                    {
                        _tags[prop.Name] = prop.Value.ValueKind switch
                        {
                            JsonValueKind.True or JsonValueKind.False => PlcScalarValue.FromBool(prop.Value.GetBoolean()),
                            JsonValueKind.Number when prop.Value.TryGetInt64(out var i) => PlcScalarValue.FromInt64(i),
                            JsonValueKind.Number => PlcScalarValue.FromDouble(prop.Value.GetDouble()),
                            JsonValueKind.String => PlcScalarValue.FromString(prop.Value.GetString() ?? string.Empty),
                            _ => PlcScalarValue.FromString(prop.Value.GetRawText())
                        };
                    }
                }
            }
        }
    }

    private void ExecuteScan(long deltaNs)
    {
        PlcTimeNs += deltaNs;
        CycleCount++;

        // Deterministic mock behavior for the demo ValveControl FB
        var openCmd = GetBool("\"InstValve\".openCmd");
        var openedFb = GetBool("\"InstValve\".openedFeedback");
        var resetCmd = GetBool("\"InstValve\".resetCmd");
        var fault = GetBool("\"InstValve\".faultActive");
        var timeoutNs = GetInt64("\"InstValve\".timeoutMs", 5000) * 1_000_000L;

        if (resetCmd)
        {
            fault = false;
            _valveTimeoutAccumNs = 0;
        }

        if (openCmd && !openedFb && !fault)
        {
            _valveTimeoutAccumNs += deltaNs;
            if (_valveTimeoutAccumNs >= timeoutNs)
            {
                fault = true;
            }
        }
        else if (!openCmd || openedFb)
        {
            _valveTimeoutAccumNs = 0;
        }

        var valveOut = openCmd && !fault;
        var pos = openedFb ? 100.0 : (valveOut ? Math.Min(99.0, GetDouble("\"InstValve\".position") + 1.0) : 0.0);

        _tags["\"InstValve\".faultActive"] = PlcScalarValue.FromBool(fault);
        _tags["\"InstValve\".valveOutput"] = PlcScalarValue.FromBool(valveOut);
        _tags["\"InstValve\".position"] = PlcScalarValue.FromDouble(pos, "REAL");
        _tags["\"InstValve\".cycleCounter"] = PlcScalarValue.FromInt64(CycleCount, "DINT");
    }

    private bool GetBool(string key) =>
        _tags.TryGetValue(key, out var v) && v.Kind == PlcScalarKind.Bool && (bool)v.RawValue;

    private long GetInt64(string key, long fallback) =>
        _tags.TryGetValue(key, out var v) && v.Kind == PlcScalarKind.Int64 ? (long)v.RawValue : fallback;

    private double GetDouble(string key) =>
        _tags.TryGetValue(key, out var v) && v.Kind == PlcScalarKind.Double ? (double)v.RawValue : 0.0;
}
