using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;

namespace TiaUt.Builder.Openness;

internal sealed class BuildJobManifest
{
    public string ProjectFile { get; set; } = string.Empty;
    public string PlcName { get; set; } = string.Empty;
    public List<string> SourceFiles { get; set; } = new();
    public string PlcsimInstanceName { get; set; } = string.Empty;
    public string CommunicationMode { get; set; } = "tcpip";
    public string TargetIp { get; set; } = string.Empty;
    public bool WithUserInterface { get; set; }
    public string? OpennessApiDir { get; set; }
}

internal sealed class DiagEntry
{
    public string severity { get; set; } = "INFO";
    public string block { get; set; } = string.Empty;
    public string message { get; set; } = string.Empty;
}

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            var manifestPath = ParseManifestArg(args);
            var json = File.ReadAllText(manifestPath);
            var job = JsonSerializer.Deserialize<BuildJobManifest>(json)
                ?? throw new InvalidDataException("Empty build manifest JSON.");

            if (!File.Exists(job.ProjectFile))
            {
                throw new FileNotFoundException($"TIA project file not found: '{job.ProjectFile}'.");
            }

            Emit("OPENING_TIA", $"Loading TIA Portal Openness API for {Path.GetFileName(job.ProjectFile)}...");
            var api = OpennessAssemblyLoader.InitializeForProject(job.ProjectFile, job.OpennessApiDir);
            var tiaPortalType = api.RequireType("Siemens.Engineering.TiaPortal");
            var tiaModeEnum = api.RequireType("Siemens.Engineering.TiaPortalMode");
            var modeName = job.WithUserInterface ? "WithUserInterface" : "WithoutUserInterface";
            Emit("OPENING_TIA", $"Loaded Openness {api.DetectedVersion} from {api.ApiDirectory}; starting TIA Portal ({modeName})...");
            var tiaMode = Enum.Parse(tiaModeEnum, modeName);

            using var tiaPortal = (IDisposable)(Activator.CreateInstance(tiaPortalType, tiaMode)
                ?? throw new InvalidOperationException("Failed to start TiaPortal instance."));

            object? project = null;
            try
            {
                var projects = GetProp(tiaPortal, "Projects")!;
                var openMethod = projects.GetType().GetMethod("Open", [typeof(FileInfo)])
                    ?? throw new MissingMethodException("ProjectComposition.Open(FileInfo) not found.");
                project = openMethod.Invoke(projects, [new FileInfo(job.ProjectFile)])
                    ?? throw new InvalidOperationException("TIA Portal Projects.Open returned null.");

                var (plcDeviceItem, plcSoftware) = FindTargetPlc(api, project, job.PlcName);
                var plcDisplayName = GetProp(plcSoftware, "Name")?.ToString() ?? "PLC_1";

                // 1. Import & generate blocks from external sources (.udt -> .db -> .scl)
                if (job.SourceFiles.Count > 0)
                {
                    Emit("IMPORTING_SOURCES", $"Importing {job.SourceFiles.Count} external source file(s) into {plcDisplayName}...");
                    ImportExternalSources(plcSoftware, job.SourceFiles);
                }

                // 2. Compile PLC software
                Emit("COMPILING", $"Compiling PLC software ({plcDisplayName})...");
                var compileDiags = CompilePlcSoftware(api, plcSoftware);
                var compileErrors = compileDiags.Count(d => d.severity == "ERROR");
                Emit("COMPILING", $"Compile finished ({compileErrors} error(s), {compileDiags.Count(d => d.severity == "WARNING")} warning(s)).", compileDiags);
                if (compileErrors > 0)
                {
                    Emit("FAILED", $"TIA Portal compilation failed with {compileErrors} error(s).", compileDiags);
                    return 1;
                }

                // 3. Download HW + SW to running PLCSIM Advanced V8.0 instance
                Emit("DOWNLOADING", $"Downloading hardware & software from {plcDisplayName} to PLCSIM Advanced ({job.PlcsimInstanceName}, mode={job.CommunicationMode})...");
                var dlDiags = DownloadToPlcsim(api, plcDeviceItem, job.CommunicationMode, job.TargetIp);
                var dlErrors = dlDiags.Count(d => d.severity == "ERROR");
                Emit("DOWNLOADING", $"Download finished ({dlErrors} error(s)).", dlDiags);
                if (dlErrors > 0)
                {
                    Emit("FAILED", $"Download to PLCSIM Advanced failed with {dlErrors} error(s).", dlDiags);
                    return 1;
                }

                return 0;
            }
            finally
            {
                if (project is not null)
                {
                    try { project.GetType().GetMethod("Close", Type.EmptyTypes)?.Invoke(project, null); }
                    catch { /* ignore close errors */ }
                }
            }
        }
        catch (Exception ex)
        {
            var root = Unwrap(ex);
            Emit("FAILED", root.Message, [new DiagEntry { severity = "ERROR", block = "", message = root.ToString() }]);
            return 1;
        }
    }

    private static (object PlcDeviceItem, object PlcSoftware) FindTargetPlc(
        OpennessAssemblyLoader api,
        object project,
        string requestedPlcName)
    {
        var swContainerType = api.RequireType("Siemens.Engineering.HW.Features.SoftwareContainer");
        var plcSoftwareType = api.RequireType("Siemens.Engineering.SW.PlcSoftware");

        var devices = (IEnumerable)(GetProp(project, "Devices") ?? Array.Empty<object>());
        var candidates = new List<(object Item, object Software, string Name)>();

        foreach (var device in devices)
        {
            var deviceItems = (IEnumerable)(GetProp(device, "DeviceItems") ?? Array.Empty<object>());
            foreach (var item in deviceItems)
            {
                var swContainer = InvokeGetService(item, swContainerType);
                if (swContainer is null) continue;
                var software = GetProp(swContainer, "Software");
                if (software is not null && plcSoftwareType.IsInstanceOfType(software))
                {
                    var name = GetProp(software, "Name")?.ToString()
                        ?? GetProp(item, "Name")?.ToString()
                        ?? "PLC";
                    candidates.Add((item, software, name));
                }
            }
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("No S7-1500 / S7-1200 G2 PlcSoftware found in template TIA Portal project.");
        }

        if (!string.IsNullOrWhiteSpace(requestedPlcName))
        {
            var exact = candidates.FirstOrDefault(c =>
                string.Equals(c.Name, requestedPlcName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact.Software is not null)
            {
                return (exact.Item, exact.Software);
            }
            throw new InvalidOperationException(
                $"PLC '{requestedPlcName}' not found in project. Found: {string.Join(", ", candidates.Select(c => c.Name))}");
        }

        return (candidates[0].Item, candidates[0].Software);
    }

    private static void ImportExternalSources(object plcSoftware, List<string> sourceFiles)
    {
        var extGroup = GetProp(plcSoftware, "ExternalSourceGroup")
            ?? throw new InvalidOperationException("PlcSoftware.ExternalSourceGroup is null.");
        var extSources = GetProp(extGroup, "ExternalSources")
            ?? throw new InvalidOperationException("ExternalSourceGroup.ExternalSources is null.");

        var findMethod = extSources.GetType().GetMethod("Find", [typeof(string)]);
        var createFromFile = extSources.GetType().GetMethod("CreateFromFile", [typeof(string), typeof(string)])
            ?? throw new MissingMethodException("PlcExternalSourceComposition.CreateFromFile(string, string) not found.");

        foreach (var filePath in sourceFiles)
        {
            var fileName = Path.GetFileName(filePath);
            var existing = findMethod?.Invoke(extSources, [fileName]);
            if (existing is not null)
            {
                existing.GetType().GetMethod("Delete", Type.EmptyTypes)?.Invoke(existing, null);
            }

            var extSrc = createFromFile.Invoke(extSources, [fileName, filePath])
                ?? throw new InvalidOperationException($"CreateFromFile failed for '{fileName}'.");

            var genMethod = extSrc.GetType().GetMethod("GenerateBlocksFromSource", Type.EmptyTypes)
                ?? extSrc.GetType().GetMethods().FirstOrDefault(m => m.Name == "GenerateBlocksFromSource");
            if (genMethod is null)
            {
                throw new MissingMethodException("PlcExternalSource.GenerateBlocksFromSource not found.");
            }

            var paramCount = genMethod.GetParameters().Length;
            genMethod.Invoke(extSrc, paramCount == 0 ? null : new object?[paramCount]);

            Emit("IMPORTING_SOURCES", $"Generated blocks from {fileName}");
        }
    }

    private static List<DiagEntry> CompilePlcSoftware(OpennessAssemblyLoader api, object plcSoftware)
    {
        var compilableType = api.RequireType("Siemens.Engineering.Compiler.ICompilable");
        var compilable = InvokeGetService(plcSoftware, compilableType)
            ?? throw new InvalidOperationException("PlcSoftware does not expose ICompilable service.");

        var compileMethod = compilable.GetType().GetMethod("Compile", Type.EmptyTypes)
            ?? throw new MissingMethodException("ICompilable.Compile() not found.");
        var result = compileMethod.Invoke(compilable, null)
            ?? throw new InvalidOperationException("ICompilable.Compile() returned null.");

        var diags = new List<DiagEntry>();
        CollectMessagesRecursive(GetProp(result, "Messages") as IEnumerable, diags);

        var state = GetProp(result, "State")?.ToString() ?? string.Empty;
        if (state.Equals("Error", StringComparison.OrdinalIgnoreCase) && diags.All(d => d.severity != "ERROR"))
        {
            diags.Add(new DiagEntry { severity = "ERROR", block = "", message = "Compilation returned State=Error." });
        }
        return diags;
    }

    private static List<DiagEntry> DownloadToPlcsim(
        OpennessAssemblyLoader api,
        object plcDeviceItem,
        string communicationMode,
        string targetIp)
    {
        var dlProviderType = api.RequireType("Siemens.Engineering.Download.DownloadProvider");
        var dlProvider = InvokeGetService(plcDeviceItem, dlProviderType)
            ?? throw new InvalidOperationException("PLC DeviceItem does not expose DownloadProvider service.");

        var config = GetProp(dlProvider, "Configuration")
            ?? throw new InvalidOperationException("DownloadProvider.Configuration is null.");
        var modes = GetProp(config, "Modes")
            ?? throw new InvalidOperationException("ConnectionConfiguration.Modes is null.");
        var mode = modes.GetType().GetMethod("Find", [typeof(string)])?.Invoke(modes, ["PN/IE"])
            ?? throw new InvalidOperationException("PN/IE connection mode not found in DownloadProvider.");

        var pcInterfaces = ((IEnumerable)(GetProp(mode, "PcInterfaces") ?? Array.Empty<object>())).Cast<object>().ToList();
        if (pcInterfaces.Count == 0)
        {
            throw new InvalidOperationException("No PN/IE PC interfaces available in TIA Portal Openness.");
        }

        string GetIfName(object iface) => GetProp(iface, "Name")?.ToString() ?? string.Empty;
        Emit("DOWNLOADING", $"Available PN/IE interfaces: [{string.Join(", ", pcInterfaces.Select(GetIfName))}]");

        var preferSoftbus = string.Equals(communicationMode, "softbus", StringComparison.OrdinalIgnoreCase);
        object pcInterface;
        if (preferSoftbus)
        {
            pcInterface =
                pcInterfaces.FirstOrDefault(i =>
                    GetIfName(i).Equals("PLCSIM", StringComparison.OrdinalIgnoreCase) ||
                    GetIfName(i).Equals("S7-PLCSIM", StringComparison.OrdinalIgnoreCase))
                ?? pcInterfaces.FirstOrDefault(i =>
                    GetIfName(i).IndexOf("PLCSIM", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    GetIfName(i).IndexOf("Virtual Ethernet", StringComparison.OrdinalIgnoreCase) < 0)
                ?? pcInterfaces[0];
        }
        else
        {
            // Default: TCP/IP Single Adapter ("Siemens PLCSIM Virtual Ethernet Adapter") for full
            // socket / MQTT / OPC UA / WinCC Unified HMI simulation compatibility.
            pcInterface =
                pcInterfaces.FirstOrDefault(i =>
                    GetIfName(i).IndexOf("PLCSIM Virtual Ethernet", StringComparison.OrdinalIgnoreCase) >= 0)
                ?? pcInterfaces.FirstOrDefault(i =>
                    GetIfName(i).IndexOf("PLCSIM", StringComparison.OrdinalIgnoreCase) >= 0)
                ?? pcInterfaces[0];
        }

        var pcName = GetIfName(pcInterface);
        Emit("DOWNLOADING", $"Using PG/PC interface: {pcName}");

        var targetInterfaces = ((IEnumerable)(GetProp(pcInterface, "TargetInterfaces") ?? Array.Empty<object>())).Cast<object>().ToList();
        if (targetInterfaces.Count == 0)
        {
            throw new InvalidOperationException($"No target interfaces found on PC interface '{pcName}'.");
        }
        var targetConfig = targetInterfaces[0];

        // Explicitly apply connection configuration if supported by this TIA version
        var applyMethod = config.GetType().GetMethods()
            .FirstOrDefault(m => m.Name == "ApplyConfiguration" && m.GetParameters().Length == 1);
        if (applyMethod is not null)
        {
            try { applyMethod.Invoke(config, [targetConfig]); } catch { /* optional in some versions */ }
        }

        // Pass ConfigurationTargetInterface (targetConfig) directly to 4-arg Download(IConfiguration, ...).
        // Do NOT pass ConfigurationAddress as the 1st argument to the 4-arg overload (causes NonRecoverableException).
        var dlOptionsType = api.RequireType("Siemens.Engineering.Download.DownloadOptions");
        var hwVal = Convert.ToInt32(Enum.Parse(dlOptionsType, "Hardware"));
        var swVal = Convert.ToInt32(Enum.Parse(dlOptionsType, "Software"));
        var loadOptions = Enum.ToObject(dlOptionsType, hwVal | swVal);

        var dlDelegateType = api.RequireType("Siemens.Engineering.Download.DownloadConfigurationDelegate");
        var preDelegate = BuildDownloadDelegate(dlDelegateType, isPre: true);
        var postDelegate = BuildDownloadDelegate(dlDelegateType, isPre: false);

        // Prefer 5-arg Download(targetConfig, onlineAddress, pre, post, options) ONLY if available & TargetIp set,
        // otherwise use standard 4-arg Download(targetConfig, pre, post, options).
        var downloadMethods = dlProvider.GetType().GetMethods().Where(m => m.Name == "Download").ToList();
        var download4 = downloadMethods.FirstOrDefault(m => m.GetParameters().Length == 4)
            ?? throw new MissingMethodException("DownloadProvider.Download(IConfiguration, pre, post, DownloadOptions) not found.");

        Emit("DOWNLOADING", $"Starting download via '{pcName}' (target={GetProp(targetConfig, "Name") ?? "X1"}, ip={targetIp})...");
        var result = download4.Invoke(dlProvider, [targetConfig, preDelegate, postDelegate, loadOptions])
            ?? throw new InvalidOperationException("DownloadProvider.Download returned null.");

        var diags = new List<DiagEntry>();
        CollectMessagesRecursive(GetProp(result, "Messages") as IEnumerable, diags);

        var state = GetProp(result, "State")?.ToString() ?? string.Empty;
        if (state.Equals("Error", StringComparison.OrdinalIgnoreCase) && diags.All(d => d.severity != "ERROR"))
        {
            diags.Add(new DiagEntry { severity = "ERROR", block = "", message = "Download returned State=Error." });
        }
        return diags;
    }

    private static Delegate BuildDownloadDelegate(Type delegateType, bool isPre)
    {
        var invoke = delegateType.GetMethod("Invoke")!;
        var param = Expression.Parameter(invoke.GetParameters()[0].ParameterType, "cfg");
        var handlerMethod = typeof(Program).GetMethod(
            nameof(HandleDownloadConfiguration),
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var call = Expression.Call(handlerMethod, Expression.Convert(param, typeof(object)), Expression.Constant(isPre));
        return Expression.Lambda(delegateType, call, param).Compile();
    }

    private static void HandleDownloadConfiguration(object cfg, bool isPre)
    {
        if (cfg is null) return;
        var type = cfg.GetType();
        var typeName = type.Name;
        var msg = GetProp(cfg, "Message")?.ToString();
        if (!string.IsNullOrWhiteSpace(msg))
        {
            Emit("DOWNLOADING", $"[{(isPre ? "Pre" : "Post")}-Download {typeName}] {msg}");
        }

        // Handle checkbox confirmations (e.g. CheckBeforeDownloadConfiguration)
        var checkedProp = type.GetProperty("Checked") ?? type.GetProperty("IsChecked");
        if (checkedProp is not null && checkedProp.CanWrite && checkedProp.PropertyType == typeof(bool))
        {
            checkedProp.SetValue(cfg, true);
        }

        // Handle selection dropdowns (TLS trust, StopModules, OverwriteSystemData, StartModules, ConsistentDownload, etc.)
        var curSelProp = type.GetProperty("CurrentSelection");
        if (curSelProp is not null && curSelProp.CanWrite && curSelProp.PropertyType.IsEnum)
        {
            var choices = Enum.GetNames(curSelProp.PropertyType);
            Emit("DOWNLOADING", $"[{(isPre ? "Pre" : "Post")}-Download {typeName}] choices=[{string.Join(", ", choices)}]");
            var preferred = typeName.IndexOf("StartModules", StringComparison.OrdinalIgnoreCase) >= 0
                ? new[] { "StartModule", "StartAll", "NoAction" }
                : typeName.IndexOf("StopModules", StringComparison.OrdinalIgnoreCase) >= 0
                    ? new[] { "StopAll", "StopModule" }
                    : new[] { "ConsiderAsTrusted", "Trust", "Connect", "Overwrite", "AcceptAll", "ConsistentDownload", "ResetToFactory", "Reinitialize", "StartModule", "StopAll", "Yes", "Continue" };

            foreach (var p in preferred)
            {
                var match = choices.FirstOrDefault(c => c.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);
                if (match is not null)
                {
                    curSelProp.SetValue(cfg, Enum.Parse(curSelProp.PropertyType, match));
                    Emit("DOWNLOADING", $"[{(isPre ? "Pre" : "Post")}-Download {typeName}] selected={match}");
                    break;
                }
            }
        }
    }

    private static void CollectMessagesRecursive(IEnumerable? messages, List<DiagEntry> dest)
    {
        if (messages is null) return;
        foreach (var msg in messages)
        {
            if (msg is null) continue;
            var state = GetProp(msg, "State")?.ToString()?.ToUpperInvariant() ?? "INFO";
            var severity = state.Contains("ERROR") ? "ERROR"
                : state.Contains("WARN") ? "WARNING"
                : "INFO";
            var desc = GetProp(msg, "Description")?.ToString()
                ?? GetProp(msg, "Message")?.ToString()
                ?? string.Empty;
            var path = GetProp(msg, "Path")?.ToString() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(desc))
            {
                dest.Add(new DiagEntry { severity = severity, block = path, message = desc });
            }

            if (GetProp(msg, "Messages") is IEnumerable nested)
            {
                CollectMessagesRecursive(nested, dest);
            }
        }
    }

    private static object? InvokeGetService(object target, Type serviceType)
    {
        var method = target.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "GetService" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
        if (method is null) return null;
        return method.MakeGenericMethod(serviceType).Invoke(target, null);
    }

    private static object? GetProp(object target, string name) =>
        target.GetType().GetProperty(name)?.GetValue(target);

    private static string ParseManifestArg(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--manifest")
            {
                return args[i + 1];
            }
        }
        throw new ArgumentException("Usage: TiaUt.Builder.Openness.exe --manifest <job.json>");
    }

    private static Exception Unwrap(Exception ex)
    {
        while (ex is TargetInvocationException tie && tie.InnerException is not null)
        {
            ex = tie.InnerException;
        }
        return ex;
    }

    private static void Emit(string phase, string message, List<DiagEntry>? diagnostics = null)
    {
        var payload = new
        {
            phase,
            message,
            diagnostics = diagnostics ?? new List<DiagEntry>()
        };
        Console.WriteLine(JsonSerializer.Serialize(payload));
        Console.Out.Flush();
    }
}
