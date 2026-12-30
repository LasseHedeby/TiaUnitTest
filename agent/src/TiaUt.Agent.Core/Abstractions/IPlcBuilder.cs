namespace TiaUt.Agent.Core.Abstractions;

public sealed record BuildSourceItem(string Filename, byte[] Content, int ImportOrder);

public sealed record BuildDiagnosticItem(string Severity, string BlockName, string Message);

public sealed record BuildProgressEvent(
    string Phase,
    string Message,
    IReadOnlyList<BuildDiagnosticItem> Diagnostics,
    string? VsmcSha256 = null,
    long VsmcSizeBytes = 0,
    bool CacheHit = false,
    bool Success = false);

public sealed record TemplateDescriptor(
    string TemplateId,
    string ProjectFilePath,
    string TiaVersion);

public sealed record PlcBuildRequest(
    string BuildKey,
    PlcCpuFamily CpuFamily,
    string TemplateId,
    string? PlcName,
    IReadOnlyList<BuildSourceItem> Sources,
    bool ForceRebuild);

/// <summary>
/// Builds a VSMC snapshot from standalone SCL/DB/UDT sources or a whitelisted TIA template project.
/// </summary>
public interface IPlcBuilder
{
    bool IsEnabled { get; }
    IReadOnlyList<TemplateDescriptor> ListTemplates();

    IAsyncEnumerable<BuildProgressEvent> BuildAsync(
        PlcBuildRequest request,
        CancellationToken ct = default);
}
