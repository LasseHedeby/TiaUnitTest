namespace TiaUt.Agent.Core.Abstractions;

public enum PlcCpuFamily
{
    S7_1500,
    S7_1200_G2
}

public enum PlcOperatingState
{
    Unspecified,
    Off,
    Booting,
    Stop,
    Startup,
    Run,
    Freeze
}

public enum PlcResetMode
{
    ColdRestart,
    SnapshotRestore,
    None
}

public enum PlcScalarKind
{
    Bool,
    Int64,
    UInt64,
    Double,
    DurationNs,
    String,
    Bytes
}

public sealed record PlcScalarValue(
    PlcScalarKind Kind,
    object RawValue,
    string? IecTypeHint = null)
{
    public static PlcScalarValue FromBool(bool v, string? hint = null) => new(PlcScalarKind.Bool, v, hint ?? "BOOL");
    public static PlcScalarValue FromInt64(long v, string? hint = null) => new(PlcScalarKind.Int64, v, hint ?? "DINT");
    public static PlcScalarValue FromUInt64(ulong v, string? hint = null) => new(PlcScalarKind.UInt64, v, hint ?? "UDINT");
    public static PlcScalarValue FromDouble(double v, string? hint = null) => new(PlcScalarKind.Double, v, hint ?? "LREAL");
    public static PlcScalarValue FromDurationNs(long ns, string? hint = null) => new(PlcScalarKind.DurationNs, ns, hint ?? "TIME");
    public static PlcScalarValue FromString(string v, string? hint = null) => new(PlcScalarKind.String, v, hint ?? "STRING");
    public static PlcScalarValue FromBytes(byte[] v, string? hint = null) => new(PlcScalarKind.Bytes, v, hint);
}

public sealed record PlcTagDescriptor(string Path, string DataType, string Area);

public sealed record PlcTagReadResult(string Path, PlcScalarValue? Value, string? Error = null);

public sealed record PlcStepOutcome(long PlcTimeNs, long CycleCount, PlcOperatingState State);

public sealed record DriverDiagnosticInfo(
    string DriverName,
    string ApiVersion,
    IReadOnlyList<string> Warnings);

public sealed record PlcInstanceOptions(
    string InstanceName,
    PlcCpuFamily CpuFamily,
    string? VsmcWorkingDirectory,
    string? AttachExistingInstance,
    IReadOnlyList<string> DbFilters,
    bool IncludeNonHmiTags);

/// <summary>
/// Represents a single leased virtual PLC instance controlled by a driver.
/// </summary>
public interface IPlcInstanceHandle : IAsyncDisposable
{
    string InstanceName { get; }
    PlcCpuFamily CpuFamily { get; }
    PlcOperatingState State { get; }
    long PlcTimeNs { get; }
    long CycleCount { get; }
    bool IsAttachedExternal { get; }

    Task<IReadOnlyList<PlcTagDescriptor>> SyncTagListAsync(
        IReadOnlyList<string> dbFilters,
        bool includeNonHmiTags,
        CancellationToken ct = default);

    Task<IReadOnlyList<PlcTagReadResult>> ReadTagsAsync(
        IReadOnlyList<string> paths,
        CancellationToken ct = default);

    Task WriteTagsAsync(
        IReadOnlyList<(string Path, PlcScalarValue Value)> writes,
        CancellationToken ct = default);

    Task<PlcStepOutcome> StepCyclesAsync(int cycles, CancellationToken ct = default);

    Task<PlcStepOutcome> AdvanceTimeAsync(
        long durationNs,
        double scaleFactor = 0.0,
        CancellationToken ct = default);

    Task<PlcStepOutcome> ColdRestartAsync(CancellationToken ct = default);

    Task PowerOffForSnapshotRestoreAsync(CancellationToken ct = default);

    Task PowerOnAfterSnapshotRestoreAsync(
        IReadOnlyList<string> dbFilters,
        bool includeNonHmiTags,
        CancellationToken ct = default);
}

/// <summary>
/// Pluggable simulation backend (PLCSIM Advanced V8.0 on Windows, or Mock driver on Linux/CI).
/// </summary>
public interface IPlcDriver
{
    DriverDiagnosticInfo GetDiagnosticInfo();

    Task<IPlcInstanceHandle> AcquireInstanceAsync(
        PlcInstanceOptions options,
        CancellationToken ct = default);

    /// <summary>
    /// Boots a fresh virtual PLC instance in Default mode (powered on, ready for TIA Openness download)
    /// backed by <paramref name="vsmcOutputDir"/>. Disposing the returned handle powers off and flushes the VSMC.
    /// </summary>
    Task<IAsyncDisposable> AcquireDownloadTargetAsync(
        PlcCpuFamily cpuFamily,
        string instanceName,
        string vsmcOutputDir,
        string communicationMode = "tcpip",
        string? ipAddress = null,
        string? subnetMask = null,
        CancellationToken ct = default);
}
