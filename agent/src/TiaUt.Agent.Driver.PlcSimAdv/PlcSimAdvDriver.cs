using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using TiaUt.Agent.Core.Abstractions;

namespace TiaUt.Agent.Driver.PlcSimAdv;

/// <summary>
/// S7-PLCSIM Advanced V8.0+ driver supporting S7-1500 and S7-1200 G2 virtual controllers
/// booted from isolated Virtual SIMATIC Memory Card (VSMC) directories.
/// </summary>
public sealed class PlcSimAdvDriver : IPlcDriver
{
    private readonly PlcSimAdvApiContext _api;
    private readonly ILogger<PlcSimAdvDriver> _logger;

    [SupportedOSPlatform("windows")]
    public PlcSimAdvDriver(string? explicitApiPath, ILogger<PlcSimAdvDriver> logger)
    {
        _logger = logger;
        _api = PlcSimAdvApiContext.Load(explicitApiPath);
        _logger.LogInformation(
            "Loaded PLCSIM Advanced API v{Version} from {Path}",
            _api.DetectedVersion, _api.DllPath);
    }

    public DriverDiagnosticInfo GetDiagnosticInfo()
    {
        var warnings = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                warnings.Add(
                    "Agent is running non-elevated. Ensure PLCSIM Advanced Runtime Manager runs under the same user session and privilege level.");
            }
        }

        return new DriverDiagnosticInfo(
            DriverName: "plcsim-advanced",
            ApiVersion: _api.DetectedVersion,
            Warnings: warnings);
    }

    public async Task<IPlcInstanceHandle> AcquireInstanceAsync(
        PlcInstanceOptions options,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            object instance;
            bool attachedExternal = !string.IsNullOrWhiteSpace(options.AttachExistingInstance);

            if (attachedExternal)
            {
                instance = InvokeStatic(
                    _api.RuntimeManagerType,
                    "CreateInterface",
                    [options.AttachExistingInstance!])
                    ?? InvokeStatic(_api.RuntimeManagerType, "GetInstance", [options.AttachExistingInstance!])
                    ?? throw new InvalidOperationException(
                        $"Could not attach to existing PLCSIM Advanced instance '{options.AttachExistingInstance}'.");

                return (IPlcInstanceHandle)new PlcSimAdvInstanceHandle(
                    _api, instance, options.InstanceName, options.CpuFamily, isAttachedExternal: true, _logger);
            }

            var cpuEnumValue = ResolveCpuTypeEnum(options.CpuFamily);
            instance = RegisterNewInstance(cpuEnumValue, options.InstanceName);

            if (!string.IsNullOrWhiteSpace(options.VsmcWorkingDirectory))
            {
                SetStoragePath(instance, options.VsmcWorkingDirectory);
            }

            // Subscribe OnSyncPointReached BEFORE PowerOn/Run so the initial Cycle-0 sync point is consumed cleanly.
            var handle = new PlcSimAdvInstanceHandle(
                _api, instance, options.InstanceName, options.CpuFamily, isAttachedExternal: false, _logger);
            handle.BootToCycleZero(ct);
            return (IPlcInstanceHandle)handle;
        }, ct);
    }

    public async Task<IAsyncDisposable> AcquireDownloadTargetAsync(
        PlcCpuFamily cpuFamily,
        string instanceName,
        string vsmcOutputDir,
        string communicationMode = "tcpip",
        string? ipAddress = null,
        string? subnetMask = null,
        CancellationToken ct = default)
    {
        return await Task.Run<IAsyncDisposable>(() =>
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(vsmcOutputDir);
            var useSoftbus = string.Equals(communicationMode, "softbus", StringComparison.OrdinalIgnoreCase);
            // In PLCSIM Advanced V8.0, CommunicationInterface on IInstance is read-only;
            // the writable setting is SimulationRuntimeManager.NetworkMode (must be set BEFORE RegisterInstance/PowerOn).
            TrySetManagerNetworkMode(useSoftbus ? "Softbus" : "TCPIP_SingleAdapter", useSoftbus ? "Softbus" : "TCPIP");

            var cpuEnumValue = ResolveCpuTypeEnum(cpuFamily);
            var instance = RegisterNewInstance(cpuEnumValue, instanceName);
            SetStoragePath(instance, vsmcOutputDir);

            // Power on in Default mode (not frozen) so TIA Openness DownloadProvider can discover & download HW+SW.
            InvokeWithOptionalTimeout(instance, "PowerOn", 60_000u);

            if (!useSoftbus && !string.IsNullOrWhiteSpace(ipAddress))
            {
                TryConfigureIpSuite(instance, ipAddress, subnetMask ?? "255.255.255.0", "0.0.0.0");
                Thread.Sleep(500);
            }

            var commIf = instance.GetType().GetProperty("CommunicationInterface")?.GetValue(instance)?.ToString() ?? "unknown";
            var ips = instance.GetType().GetProperty("ControllerIP")?.GetValue(instance) as string[] ?? Array.Empty<string>();
            _logger.LogInformation(
                "PLCSIM download target '{Name}' ready: CommunicationInterface={CommIf}, ControllerIP=[{Ips}]",
                instanceName, commIf, string.Join(", ", ips));

            return new DownloadTargetHandle(instance, instanceName, _logger);
        }, ct);
    }

    private void TrySetManagerNetworkMode(params string[] preferredModes)
    {
        try
        {
            var prop = _api.RuntimeManagerType.GetProperty("NetworkMode", BindingFlags.Public | BindingFlags.Static);
            if (prop is null || !prop.CanWrite || !prop.PropertyType.IsEnum)
            {
                _logger.LogWarning("SimulationRuntimeManager.NetworkMode property not found or not writable.");
                return;
            }

            var names = Enum.GetNames(prop.PropertyType);
            var current = prop.GetValue(null)?.ToString();
            string? match = null;
            foreach (var candidate in preferredModes)
            {
                match = names.FirstOrDefault(n => string.Equals(n, candidate, StringComparison.OrdinalIgnoreCase))
                    ?? names.FirstOrDefault(n => n.Contains(candidate, StringComparison.OrdinalIgnoreCase));
                if (match is not null) break;
            }

            if (match is null)
            {
                _logger.LogWarning("No matching NetworkMode for [{Pref}]. Available: [{All}]", string.Join(", ", preferredModes), string.Join(", ", names));
                return;
            }

            if (!string.Equals(current, match, StringComparison.OrdinalIgnoreCase))
            {
                prop.SetValue(null, Enum.Parse(prop.PropertyType, match));
            }
            _logger.LogInformation(
                "PLCSIM SimulationRuntimeManager.NetworkMode={Mode} (prev={Prev}, available=[{All}])",
                match, current ?? "null", string.Join(", ", names));
        }
        catch (Exception ex)
        {
            var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
            _logger.LogWarning(inner, "Failed to set SimulationRuntimeManager.NetworkMode: {Msg}", inner.Message);
        }
    }

    private void TryConfigureIpSuite(object instance, string ip, string mask, string gateway)
    {
        try
        {
            var ipSuiteType = _api.ApiAssembly.GetType("Siemens.Simatic.Simulation.Runtime.SIPSuite4");
            if (ipSuiteType is null)
            {
                _logger.LogWarning("SIPSuite4 type not found in PLCSIM Advanced API; skipping SetIPSuite.");
                return;
            }

            var suite = CreateSipSuite4(ipSuiteType, ip, mask, gateway);
            if (suite is null)
            {
                var ctors = ipSuiteType.GetConstructors()
                    .Select(c => $"({string.Join(", ", c.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
                _logger.LogWarning("Could not construct SIPSuite4. Constructors: [{Ctors}]", string.Join("; ", ctors));
                return;
            }

            var setMethod = instance.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "SetIPSuite" && m.GetParameters().Length == 3);
            if (setMethod is not null)
            {
                var p0Type = setMethod.GetParameters()[0].ParameterType;
                object ifaceIndex = p0Type == typeof(uint) ? 0u : Convert.ChangeType(0, p0Type);
                setMethod.Invoke(instance, [ifaceIndex, suite, true]);
                _logger.LogInformation("Configured PLCSIM virtual IP suite: {Ip}/{Mask}", ip, mask);
                return;
            }

            var setMethod2 = instance.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "SetIPSuite" && m.GetParameters().Length == 2);
            if (setMethod2 is not null)
            {
                var p0Type = setMethod2.GetParameters()[0].ParameterType;
                object ifaceIndex = p0Type == typeof(uint) ? 0u : Convert.ChangeType(0, p0Type);
                setMethod2.Invoke(instance, [ifaceIndex, suite]);
                _logger.LogInformation("Configured PLCSIM virtual IP suite: {Ip}/{Mask}", ip, mask);
            }
        }
        catch (Exception ex)
        {
            var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
            _logger.LogWarning(inner, "SetIPSuite({Ip}/{Mask}) failed: {Msg}", ip, mask, inner.Message);
        }
    }

    private static object? CreateSipSuite4(Type ipSuiteType, string ip, string mask, string gateway)
    {
        var ctor3Str = ipSuiteType.GetConstructor([typeof(string), typeof(string), typeof(string)]);
        if (ctor3Str is not null)
        {
            return ctor3Str.Invoke([ip, mask, gateway]);
        }

        // Fallback: SIPSuite4(uint ip, uint mask, uint gw) in host byte order
        var ctor3Uint = ipSuiteType.GetConstructor([typeof(uint), typeof(uint), typeof(uint)]);
        if (ctor3Uint is not null)
        {
            static uint ToUInt32(string ipv4)
            {
                var b = System.Net.IPAddress.Parse(ipv4).GetAddressBytes();
                return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            }
            return ctor3Uint.Invoke([ToUInt32(ip), ToUInt32(mask), ToUInt32(gateway)]);
        }

        // Fallback: default struct + field/property assignment
        var obj = Activator.CreateInstance(ipSuiteType);
        if (obj is null) return null;
        void TrySet(string[] names, string val)
        {
            foreach (var n in names)
            {
                var f = ipSuiteType.GetField(n);
                if (f is not null && f.FieldType == typeof(string)) { f.SetValue(obj, val); return; }
                var p = ipSuiteType.GetProperty(n);
                if (p is not null && p.CanWrite && p.PropertyType == typeof(string)) { p.SetValue(obj, val); return; }
            }
        }
        TrySet(["IPAddress", "IpAddress"], ip);
        TrySet(["SubnetMask"], mask);
        TrySet(["DefaultGateway", "Gateway"], gateway);
        return obj;
    }

    private sealed class DownloadTargetHandle : IAsyncDisposable
    {
        private readonly object _instance;
        private readonly string _name;
        private readonly ILogger _logger;

        public DownloadTargetHandle(object instance, string name, ILogger logger)
        {
            _instance = instance;
            _name = name;
            _logger = logger;
        }

        public async ValueTask DisposeAsync()
        {
            await Task.Run(() =>
            {
                try { InvokeWithOptionalTimeout(_instance, "PowerOff", 30_000u); }
                catch (Exception ex) { _logger.LogDebug(ex, "PowerOff download target {Name}", _name); }

                try { _instance.GetType().GetMethod("UnregisterInstance", Type.EmptyTypes)?.Invoke(_instance, null); }
                catch (Exception ex) { _logger.LogDebug(ex, "Unregister download target {Name}", _name); }
            });
        }
    }

    private object ResolveCpuTypeEnum(PlcCpuFamily family)
    {
        var candidates = family switch
        {
            PlcCpuFamily.S7_1500 => new[]
            {
                "CPU1500_Unspecified",
                "SRCT_1500_Unspecified",
                "CPU1500"
            },
            PlcCpuFamily.S7_1200_G2 => new[]
            {
                "CPU1200_G2_Unspecified",
                "CPU1200G2_Unspecified",
                "SRCT_1200_G2_Unspecified",
                "CPU1200_Unspecified"
            },
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unsupported CPU family.")
        };

        var availableNames = Enum.GetNames(_api.CpuTypeEnum);
        foreach (var candidate in candidates)
        {
            var match = availableNames.FirstOrDefault(n => string.Equals(n, candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return Enum.Parse(_api.CpuTypeEnum, match);
            }
        }

        // Fallback fuzzy search for S7-1200 G2 / S7-1500 unspecified enum names in V8.0+
        var fuzzy = family == PlcCpuFamily.S7_1200_G2
            ? availableNames.FirstOrDefault(n => n.Contains("1200", StringComparison.OrdinalIgnoreCase) && n.Contains("Unspecified", StringComparison.OrdinalIgnoreCase))
              ?? availableNames.FirstOrDefault(n => n.Contains("1200", StringComparison.OrdinalIgnoreCase))
            : availableNames.FirstOrDefault(n => n.Contains("1500", StringComparison.OrdinalIgnoreCase) && n.Contains("Unspecified", StringComparison.OrdinalIgnoreCase));

        if (fuzzy is not null)
        {
            return Enum.Parse(_api.CpuTypeEnum, fuzzy);
        }

        throw new NotSupportedException(
            $"CPU family '{family}' is not supported by PLCSIM Advanced API v{_api.DetectedVersion}. " +
            $"Available ECPUType values: {string.Join(", ", availableNames)}");
    }

    private object RegisterNewInstance(object cpuTypeEnum, string instanceName)
    {
        // Try RegisterInstance(ECPUType, string) first, then RegisterInstance(string)
        var methods = _api.RuntimeManagerType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == "RegisterInstance")
            .ToList();

        var withCpu = methods.FirstOrDefault(m =>
        {
            var p = m.GetParameters();
            return p.Length == 2 && p[0].ParameterType == _api.CpuTypeEnum && p[1].ParameterType == typeof(string);
        });

        if (withCpu is not null)
        {
            return withCpu.Invoke(null, [cpuTypeEnum, instanceName])
                ?? throw new InvalidOperationException("RegisterInstance returned null.");
        }

        var nameOnly = methods.FirstOrDefault(m =>
        {
            var p = m.GetParameters();
            return p.Length == 1 && p[0].ParameterType == typeof(string);
        });

        if (nameOnly is not null)
        {
            return nameOnly.Invoke(null, [instanceName])
                ?? throw new InvalidOperationException("RegisterInstance returned null.");
        }

        throw new MissingMethodException("No compatible SimulationRuntimeManager.RegisterInstance overload found.");
    }

    internal static void SetStoragePath(object instance, string storagePath)
    {
        var type = instance.GetType();
        var prop = type.GetProperty("StoragePath");
        if (prop is not null && prop.CanWrite)
        {
            prop.SetValue(instance, storagePath);
            return;
        }

        var method = type.GetMethod("SetStoragePath", [typeof(string)]);
        if (method is not null)
        {
            method.Invoke(instance, [storagePath]);
            return;
        }

        throw new MissingMemberException("PLCSIM Advanced IInstance exposes neither StoragePath property nor SetStoragePath method.");
    }

    internal static void InvokePowerOnAndRun(object instance, PlcSimAdvApiContext api, CancellationToken ct)
    {
        InvokeWithOptionalTimeout(instance, "PowerOn", 60_000u);
        ct.ThrowIfCancellationRequested();

        // Enter SingleStep_C BEFORE Run() so the CPU freezes at Cycle 0 (no free-running OB1 scans leak before Step 1).
        TrySetOperatingModeStatic(instance, api, "SingleStep_C", "SingleStep", "SingleStep_CP");

        InvokeWithOptionalTimeout(instance, "Run", 30_000u);
    }

    internal static string? TrySetOperatingModeStatic(object instance, PlcSimAdvApiContext api, params string[] preferredNames)
    {
        var prop = instance.GetType().GetProperty("OperatingMode");
        var enumType = api.OperatingModeEnum ?? prop?.PropertyType;
        if (prop is null || !prop.CanWrite || enumType is null || !enumType.IsEnum)
        {
            return null;
        }

        var available = Enum.GetNames(enumType);
        foreach (var candidate in preferredNames)
        {
            var match = available.FirstOrDefault(n => string.Equals(n, candidate, StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(n => n.Contains(candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                prop.SetValue(instance, Enum.Parse(enumType, match));
                return match;
            }
        }

        return null;
    }

    internal static void InvokeWithOptionalTimeout(object target, string methodName, uint timeoutMs)
    {
        var type = target.GetType();
        var withTimeout = type.GetMethod(methodName, [typeof(uint)]);
        if (withTimeout is not null)
        {
            withTimeout.Invoke(target, [timeoutMs]);
            return;
        }

        var parameterless = type.GetMethod(methodName, Type.EmptyTypes);
        if (parameterless is not null)
        {
            parameterless.Invoke(target, null);
            return;
        }

        throw new MissingMethodException($"Method '{methodName}' not found on {type.FullName}.");
    }

    private static object? InvokeStatic(Type type, string methodName, object[] args)
    {
        var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static, args.Select(a => a.GetType()).ToArray());
        return method?.Invoke(null, args);
    }
}

internal sealed class PlcSimAdvInstanceHandle : IPlcInstanceHandle
{
    private readonly PlcSimAdvApiContext _api;
    private readonly object _instance;
    private readonly ILogger _logger;
    private readonly Dictionary<string, string> _tagNameMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _tagTypeMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ManualResetEventSlim _syncPointReached = new(false);
    private bool _syncEventSubscribed;
    private long _lastSyncDeltaNs;
    private string? _currentOperatingMode;
    private long _plcTimeNs;
    private long _cycleCount;

    public PlcSimAdvInstanceHandle(
        PlcSimAdvApiContext api,
        object instance,
        string instanceName,
        PlcCpuFamily cpuFamily,
        bool isAttachedExternal,
        ILogger logger)
    {
        _api = api;
        _instance = instance;
        InstanceName = instanceName;
        CpuFamily = cpuFamily;
        IsAttachedExternal = isAttachedExternal;
        _logger = logger;

        SubscribeSyncPointEvent();
        _currentOperatingMode = ReadProperty<object>("OperatingMode")?.ToString();
        LogSyncCapabilities();
    }

    internal void BootToCycleZero(CancellationToken ct)
    {
        _syncPointReached.Reset();
        Interlocked.Exchange(ref _lastSyncDeltaNs, 0);
        PlcSimAdvDriver.InvokePowerOnAndRun(_instance, _api, ct);
        _currentOperatingMode = ReadProperty<object>("OperatingMode")?.ToString();
        WaitUntilFrozen(ct, timeoutMs: 5_000);
        // Drain the initial Cycle-0 sync event so the first test step never sees a stale wakeup.
        _syncPointReached.Reset();
        Interlocked.Exchange(ref _lastSyncDeltaNs, 0);
        _plcTimeNs = 0;
        _cycleCount = 0;
    }

    public string InstanceName { get; }
    public PlcCpuFamily CpuFamily { get; }
    public bool IsAttachedExternal { get; }
    public long PlcTimeNs => _plcTimeNs;
    public long CycleCount => _cycleCount;

    public PlcOperatingState State => MapOperatingState(ReadProperty<object>("OperatingState")?.ToString());

    public Task<IReadOnlyList<PlcTagDescriptor>> SyncTagListAsync(
        IReadOnlyList<string> dbFilters,
        bool includeNonHmiTags,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var detailsEnum = ResolveTagListDetails("IOMCTDB", "IO", "DB");
            var hmiVisibleOnly = !includeNonHmiTags;

            // PLCSIM Advanced expects space-separated quoted DB names when filtering;
            // if filtered sync yields 0 tags, retry unfiltered so test suites don't silently miss DBs.
            InvokeUpdateTagList(detailsEnum, hmiVisibleOnly, dbFilters);
            var descriptors = CollectTagDescriptors();

            if (descriptors.Count == 0 && dbFilters.Count > 0)
            {
                _logger.LogWarning(
                    "UpdateTagList with dbFilters=[{Filters}] returned 0 tags; retrying without DB filter.",
                    string.Join(", ", dbFilters));
                InvokeUpdateTagList(detailsEnum, hmiVisibleOnly, Array.Empty<string>());
                descriptors = CollectTagDescriptors();
            }

            RebuildTagLookup(descriptors);
            _logger.LogInformation(
                "Synced {Count} tags for instance {Instance} (sample: {Sample})",
                descriptors.Count,
                InstanceName,
                string.Join(", ", descriptors.Take(8).Select(d => $"{d.Path}:{d.DataType}")));

            return (IReadOnlyList<PlcTagDescriptor>)descriptors;
        }, ct);
    }

    private void InvokeUpdateTagList(object detailsEnum, bool hmiVisibleOnly, IReadOnlyList<string> dbFilters)
    {
        var filterString = dbFilters.Count == 0
            ? string.Empty
            : string.Join(" ", dbFilters.Select(FormatDbFilter));

        var updateMethods = _instance.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == "UpdateTagList")
            .ToList();

        var threeArg = updateMethods.FirstOrDefault(m => m.GetParameters().Length == 3);
        var twoArg = updateMethods.FirstOrDefault(m => m.GetParameters().Length == 2);
        var oneArg = updateMethods.FirstOrDefault(m => m.GetParameters().Length == 1);

        if (threeArg is not null && dbFilters.Count > 0)
        {
            threeArg.Invoke(_instance, [detailsEnum, hmiVisibleOnly, filterString]);
        }
        else if (twoArg is not null)
        {
            twoArg.Invoke(_instance, [detailsEnum, hmiVisibleOnly]);
        }
        else if (threeArg is not null)
        {
            threeArg.Invoke(_instance, [detailsEnum, hmiVisibleOnly, string.Empty]);
        }
        else if (oneArg is not null)
        {
            oneArg.Invoke(_instance, [detailsEnum]);
        }
        else
        {
            _instance.GetType().GetMethod("UpdateTagList", Type.EmptyTypes)?.Invoke(_instance, null);
        }
    }

    private List<PlcTagDescriptor> CollectTagDescriptors()
    {
        var descriptors = new List<PlcTagDescriptor>();
        var tagInfosObj = ReadProperty<System.Collections.IEnumerable>("TagInfos");
        if (tagInfosObj is null)
        {
            return descriptors;
        }

        foreach (var info in tagInfosObj)
        {
            if (info is null) continue;
            var t = info.GetType();
            var name = t.GetField("Name")?.GetValue(info)?.ToString()
                ?? t.GetProperty("Name")?.GetValue(info)?.ToString()
                ?? string.Empty;
            var dataType = t.GetField("PrimitiveDataType")?.GetValue(info)?.ToString()
                ?? t.GetProperty("PrimitiveDataType")?.GetValue(info)?.ToString()
                ?? t.GetField("DataType")?.GetValue(info)?.ToString()
                ?? t.GetProperty("DataType")?.GetValue(info)?.ToString()
                ?? "UNKNOWN";
            var area = t.GetField("Area")?.GetValue(info)?.ToString()
                ?? t.GetProperty("Area")?.GetValue(info)?.ToString()
                ?? "UNKNOWN";
            if (!string.IsNullOrEmpty(name))
            {
                descriptors.Add(new PlcTagDescriptor(name, dataType, area));
            }
        }

        return descriptors;
    }

    private void RebuildTagLookup(List<PlcTagDescriptor> descriptors)
    {
        _tagNameMap.Clear();
        _tagTypeMap.Clear();
        foreach (var d in descriptors)
        {
            _tagNameMap[d.Path] = d.Path;
            _tagTypeMap[d.Path] = d.DataType;

            var unquoted = StripQuotes(d.Path);
            _tagNameMap.TryAdd(unquoted, d.Path);
        }
    }

    private string ResolveTagPath(string requestedPath)
    {
        if (_tagNameMap.TryGetValue(requestedPath, out var exact))
        {
            return exact;
        }

        var unquoted = StripQuotes(requestedPath);
        if (_tagNameMap.TryGetValue(unquoted, out var normalized))
        {
            return normalized;
        }

        // PLCSIM Advanced typically expects unquoted DB paths (e.g. InstValve.openCmd)
        return unquoted;
    }

    private static string StripQuotes(string path) => path.Replace("\"", string.Empty);

    public Task<IReadOnlyList<PlcTagReadResult>> ReadTagsAsync(
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var results = new List<PlcTagReadResult>(paths.Count);
            foreach (var path in paths)
            {
                try
                {
                    var val = ReadSingleTag(path);
                    results.Add(new PlcTagReadResult(path, val));
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException tie && tie.InnerException is not null
                        ? tie.InnerException
                        : ex;
                    results.Add(new PlcTagReadResult(path, null, inner.Message));
                }
            }
            return (IReadOnlyList<PlcTagReadResult>)results;
        }, ct);
    }

    public Task WriteTagsAsync(
        IReadOnlyList<(string Path, PlcScalarValue Value)> writes,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (path, value) in writes)
            {
                WriteSingleTag(path, value);
            }
        }, ct);
    }

    public Task<PlcStepOutcome> StepCyclesAsync(int cycles, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (cycles < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cycles), "Cycle count must be non-negative.");
            }
            if (cycles == 0)
            {
                return new PlcStepOutcome(_plcTimeNs, _cycleCount, State);
            }

            var syncMethods = GetRunToNextSyncPointOverloads();
            if (syncMethods.Count > 0 && TrySetOperatingMode("SingleStep_C", "SingleStep", "SingleStep_CP"))
            {
                WaitUntilFrozen(ct, timeoutMs: 5_000);
                for (var i = 0; i < cycles; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    InvokeSingleCycleSyncPoint(syncMethods, ct);
                    _cycleCount++;
                }
            }
            else
            {
                _logger.LogWarning(
                    "SingleStep OperatingMode or RunToNextSyncPoint unavailable on {Instance}; falling back to timed scan wait.",
                    InstanceName);
                for (var i = 0; i < cycles; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(10);
                    _cycleCount++;
                    _plcTimeNs += 10_000_000;
                }
            }

            RefreshVirtualClock();
            return new PlcStepOutcome(_plcTimeNs, _cycleCount, State);
        }, ct);
    }

    public Task<PlcStepOutcome> AdvanceTimeAsync(
        long durationNs,
        double scaleFactor = 0.0,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (durationNs < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(durationNs), "Duration must be non-negative.");
            }
            if (durationNs == 0)
            {
                return new PlcStepOutcome(_plcTimeNs, _cycleCount, State);
            }

            // 1. Prefer deterministic TimespanSynchronized_C via StartProcessing(Int64 in_MinimalTimeToRun_ns)
            //    with ScaleFactor acceleration and exact virtual-time accumulation from OnSyncPointReached.
            var timespanMethod = FindTimespanAdvanceMethod();
            if (timespanMethod is not null &&
                TrySetOperatingMode("TimespanSynchronized_C", "TimespanSynchronized", "TimespanSynchronized_CP"))
            {
                var prevScaleTs = ReadProperty<double>("ScaleFactor");
                if (prevScaleTs <= 0.0) prevScaleTs = 1.0;
                var targetScaleTs = scaleFactor > 0.0 ? scaleFactor : 10.0;

                try
                {
                    WaitUntilFrozen(ct, timeoutMs: 5_000);
                    SetOptionalProperty("ScaleFactor", targetScaleTs);

                    long elapsedNs = 0;
                    const int MaxSyncRetries = 20;
                    for (var attempt = 0; attempt < MaxSyncRetries && elapsedNs < durationNs; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long remainingNs = durationNs - elapsedNs;
                        _syncPointReached.Reset();
                        Interlocked.Exchange(ref _lastSyncDeltaNs, 0);

                        var arg = ConvertDurationForParameter(timespanMethod.GetParameters()[0], remainingNs);
                        timespanMethod.Invoke(_instance, [arg]);

                        WaitForSyncPoint(ct, timeoutMs: Math.Max(30_000, (int)(remainingNs / 1_000_000L) + 15_000));

                        long deltaNs = Interlocked.Read(ref _lastSyncDeltaNs);
                        if (deltaNs > 0)
                        {
                            elapsedNs += deltaNs;
                        }
                        else if (!_syncEventSubscribed)
                        {
                            // Without event metadata, trust StartProcessing completion
                            elapsedNs = durationNs;
                        }
                    }

                    _plcTimeNs += Math.Max(elapsedNs, durationNs);
                    _cycleCount += Math.Max(1, durationNs / 10_000_000);
                    RefreshVirtualClock();
                    return new PlcStepOutcome(_plcTimeNs, _cycleCount, State);
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                    _logger.LogWarning(
                        inner,
                        "TimespanSynchronized {Method} failed ({Msg}); trying SingleStep_CT deterministic stepping.",
                        timespanMethod.Name, inner.Message);
                }
                finally
                {
                    SetOptionalProperty("ScaleFactor", prevScaleTs);
                    TrySetOperatingMode("SingleStep_C", "SingleStep", "SingleStep_CP");
                }
            }

            // 2. Second deterministic path (100% immune to host CPU load under -j N):
            //    Use SingleStep_CT with OverwrittenMinimalCycleTime_ns (capped at 50 ms to stay well under OB1 150 ms watchdog).
            var minCycleProp = _instance.GetType().GetProperty("OverwrittenMinimalCycleTime_ns");
            var syncMethods = GetRunToNextSyncPointOverloads();
            if (minCycleProp is not null && minCycleProp.CanWrite && syncMethods.Count > 0 &&
                TrySetOperatingMode("SingleStep_CT", "SingleStep_CPT"))
            {
                var prevMinCycle = minCycleProp.GetValue(_instance);
                try
                {
                    WaitUntilFrozen(ct, timeoutMs: 5_000);
                    const long MaxSafeStepNs = 50_000_000L; // 50 ms (< 150 ms default OB1 watchdog)
                    long remainingNs = durationNs;
                    while (remainingNs > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        long stepNs = Math.Min(remainingNs, MaxSafeStepNs);
                        SetTypedPropertyValue(minCycleProp, stepNs);
                        InvokeSingleCycleSyncPoint(syncMethods, ct);
                        remainingNs -= stepNs;
                        _plcTimeNs += stepNs;
                        _cycleCount++;
                    }

                    RefreshVirtualClock();
                    return new PlcStepOutcome(_plcTimeNs, _cycleCount, State);
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                    _logger.LogWarning(
                        inner,
                        "SingleStep_CT deterministic stepping failed ({Msg}); falling back to Default/ScaleFactor wait.",
                        inner.Message);
                }
                finally
                {
                    if (prevMinCycle is not null)
                    {
                        try { minCycleProp.SetValue(_instance, prevMinCycle); } catch { /* ignore */ }
                    }
                    TrySetOperatingMode("SingleStep_C", "SingleStep", "SingleStep_CP");
                }
            }

            // 3. Final fallback: Default mode with ScaleFactor + virtual-clock polling, then immediately re-freeze.
            TrySetOperatingMode("Default");
            var requestedScale = scaleFactor > 0.0 ? scaleFactor : 10.0;
            var prevScale = ReadProperty<double>("ScaleFactor");
            if (prevScale <= 0.0) prevScale = 1.0;

            try
            {
                SetOptionalProperty("ScaleFactor", requestedScale);
                var actualScale = ReadProperty<double>("ScaleFactor");
                if (actualScale <= 0.0) actualScale = 1.0;

                _logger.LogDebug(
                    "AdvanceTime fallback: requested={DurationMs}ms, requestedScale={ReqScale}, actualScale={ActScale}",
                    durationNs / 1_000_000.0, requestedScale, actualScale);

                var startPlcClock = TryReadPlcClockNs();
                if (startPlcClock.HasValue)
                {
                    var targetClock = startPlcClock.Value + durationNs;
                    var maxWallMs = Math.Max(15_000, (int)Math.Ceiling((durationNs / 1_000_000.0) * 2.5) + 5_000);
                    var deadline = Environment.TickCount64 + maxWallMs;

                    while (Environment.TickCount64 < deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        var nowClock = TryReadPlcClockNs();
                        if (nowClock.HasValue && nowClock.Value >= targetClock)
                        {
                            break;
                        }
                        Thread.Sleep(15);
                    }
                }
                else
                {
                    var wallMs = Math.Max(1, (int)Math.Ceiling((durationNs / 1_000_000.0) / actualScale)) + 50;
                    ct.WaitHandle.WaitOne(wallMs);
                    ct.ThrowIfCancellationRequested();
                }

                _plcTimeNs += durationNs;
                _cycleCount += Math.Max(1, durationNs / 10_000_000);
            }
            finally
            {
                SetOptionalProperty("ScaleFactor", prevScale);
                if (TrySetOperatingMode("SingleStep_C", "SingleStep", "SingleStep_CP"))
                {
                    WaitUntilFrozen(CancellationToken.None, timeoutMs: 2_000);
                }
            }

            RefreshVirtualClock();
            return new PlcStepOutcome(_plcTimeNs, _cycleCount, State);
        }, ct);
    }

    private MethodInfo? FindTimespanAdvanceMethod()
    {
        var candidates = _instance.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name is "RunToNextSyncPoint" or "StartProcessing")
            .Where(m => m.GetParameters().Length == 1)
            .ToList();

        foreach (var m in candidates)
        {
            var pt = m.GetParameters()[0].ParameterType;
            var pn = (m.GetParameters()[0].Name ?? string.Empty).ToLowerInvariant();
            if (pn.Contains("iosystem") || pn.Contains("pip"))
            {
                continue;
            }
            if (pt == typeof(long) || pt == typeof(ulong) || pt == typeof(int) || pt == typeof(uint) || pt == typeof(TimeSpan))
            {
                return m;
            }
        }

        return null;
    }

    private static object ConvertDurationForParameter(ParameterInfo param, long durationNs)
    {
        var name = (param.Name ?? string.Empty).ToLowerInvariant();
        var pt = param.ParameterType;

        if (pt == typeof(TimeSpan))
        {
            return TimeSpan.FromTicks(Math.Max(1L, durationNs / 100L));
        }

        long scaled = name.EndsWith("_ms") || name.Contains("milli")
            ? Math.Max(1L, durationNs / 1_000_000L)
            : name.EndsWith("_us") || name.Contains("micro")
                ? Math.Max(1L, durationNs / 1_000L)
                : durationNs;

        if (pt == typeof(ulong)) return (ulong)scaled;
        if (pt == typeof(long)) return scaled;
        if (pt == typeof(uint)) return checked((uint)scaled);
        if (pt == typeof(int)) return checked((int)scaled);
        return Convert.ChangeType(scaled, pt);
    }

    private void SetTypedPropertyValue(PropertyInfo prop, long value)
    {
        var pt = prop.PropertyType;
        object converted = pt == typeof(ulong) ? (ulong)value
            : pt == typeof(uint) ? checked((uint)value)
            : pt == typeof(int) ? checked((int)value)
            : pt == typeof(long) ? value
            : Convert.ChangeType(value, pt);
        prop.SetValue(_instance, converted);
    }

    private List<MethodInfo> GetRunToNextSyncPointOverloads() =>
        _instance.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == "RunToNextSyncPoint")
            .ToList();

    private void InvokeSingleCycleSyncPoint(List<MethodInfo> overloads, CancellationToken ct)
    {
        var zeroArg = overloads.FirstOrDefault(m => m.GetParameters().Length == 0);
        var oneArgUint = overloads.FirstOrDefault(m =>
            m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(uint));
        var twoArg = overloads.FirstOrDefault(m =>
            m.GetParameters().Length == 2 &&
            m.GetParameters()[0].ParameterType == typeof(uint) &&
            m.GetParameters()[1].ParameterType == typeof(ulong));

        _syncPointReached.Reset();

        if (zeroArg is not null)
        {
            zeroArg.Invoke(_instance, null);
        }
        else if (oneArgUint is not null)
        {
            var pname = (oneArgUint.GetParameters()[0].Name ?? string.Empty).ToLowerInvariant();
            oneArgUint.Invoke(_instance, [pname.Contains("timeout") ? 10_000u : 0u]);
        }
        else if (twoArg is not null)
        {
            twoArg.Invoke(_instance, [0u, 0ul]);
        }
        else
        {
            throw new MissingMethodException("No supported RunToNextSyncPoint overload found.");
        }

        WaitForSyncPoint(ct, timeoutMs: 10_000);
    }

    private bool TrySetOperatingMode(params string[] preferredNames)
    {
        var prop = _instance.GetType().GetProperty("OperatingMode");
        var enumType = _api.OperatingModeEnum ?? prop?.PropertyType;
        if (prop is null || !prop.CanWrite || enumType is null || !enumType.IsEnum)
        {
            return false;
        }

        var available = Enum.GetNames(enumType);
        foreach (var candidate in preferredNames)
        {
            var match = available.FirstOrDefault(n => string.Equals(n, candidate, StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(n => n.Contains(candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                if (string.Equals(_currentOperatingMode, match, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                prop.SetValue(_instance, Enum.Parse(enumType, match));
                _currentOperatingMode = match;
                return true;
            }
        }

        return false;
    }

    private void WaitUntilFrozen(CancellationToken ct, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (State != PlcOperatingState.Freeze && Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_syncPointReached.Wait(20, ct))
            {
                return;
            }
        }
    }

    private void WaitForSyncPoint(CancellationToken ct, int timeoutMs)
    {
        if (_syncEventSubscribed)
        {
            if (!_syncPointReached.Wait(timeoutMs, ct))
            {
                throw new TimeoutException($"Timed out waiting for PLCSIM Advanced OnSyncPointReached ({timeoutMs} ms).");
            }
            return;
        }

        // Fallback polling if OnSyncPointReached event was not found
        var deadline = Environment.TickCount64 + timeoutMs;
        Thread.Sleep(5);
        while (State != PlcOperatingState.Freeze && Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(10);
        }
    }

    private void OnSyncPointCallback(long timeSinceLastSyncPointNs)
    {
        Interlocked.Exchange(ref _lastSyncDeltaNs, timeSinceLastSyncPointNs);
        _syncPointReached.Set();
    }

    private void SubscribeSyncPointEvent()
    {
        try
        {
            var ev = _instance.GetType().GetEvent("OnSyncPointReached");
            if (ev?.EventHandlerType is null)
            {
                return;
            }

            var invoke = ev.EventHandlerType.GetMethod("Invoke");
            if (invoke is null)
            {
                return;
            }

            var paramInfos = invoke.GetParameters();
            var parameters = paramInfos
                .Select(p => Expression.Parameter(p.ParameterType, p.Name))
                .ToArray();

            // Capture in_TimeSinceLastSyncPoint_ns (first Int64 parameter in Siemens delegate signature).
            var deltaParam = parameters.FirstOrDefault(p => p.Type == typeof(long));
            Expression deltaExpr = deltaParam is not null ? deltaParam : Expression.Constant(0L);

            var cbMethod = typeof(PlcSimAdvInstanceHandle).GetMethod(
                nameof(OnSyncPointCallback),
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            var call = Expression.Call(Expression.Constant(this), cbMethod, deltaExpr);

            var handler = Expression.Lambda(ev.EventHandlerType, call, parameters).Compile();
            ev.AddEventHandler(_instance, handler);
            _syncEventSubscribed = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not subscribe to OnSyncPointReached event; will poll OperatingState.");
        }
    }

    private void LogSyncCapabilities()
    {
        var methods = _instance.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name.Contains("SyncPoint", StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains("Processing", StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains("TimeSpan", StringComparison.OrdinalIgnoreCase))
            .Select(m => $"{m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
        var props = _instance.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.Name.Contains("CycleTime", StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains("TimeSpan", StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains("Scale", StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains("OperatingMode", StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{p.PropertyType.Name} {p.Name}");
        var modes = _api.OperatingModeEnum is not null
            ? string.Join(", ", Enum.GetNames(_api.OperatingModeEnum))
            : "none";
        _logger.LogInformation(
            "PLCSIM sync capabilities for {Instance}: OperatingModes=[{Modes}], Methods=[{Methods}], Props=[{Props}], SyncEvent={HasEvent}",
            InstanceName, modes, string.Join("; ", methods), string.Join("; ", props), _syncEventSubscribed);
    }

    private long? TryReadPlcClockNs()
    {
        var sysTime = ReadProperty<DateTime?>("SystemTime");
        if (sysTime.HasValue && sysTime.Value != default)
        {
            return sysTime.Value.Ticks * 100L; // 1 .NET tick = 100 ns
        }
        return null;
    }

    public Task<PlcStepOutcome> ColdRestartAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            // Stop -> SingleStep_C -> Run freezes deterministically at cycle 0 and drains initial sync event.
            PlcSimAdvDriver.InvokeWithOptionalTimeout(_instance, "Stop", 30_000u);
            _syncPointReached.Reset();
            Interlocked.Exchange(ref _lastSyncDeltaNs, 0);
            _currentOperatingMode = PlcSimAdvDriver.TrySetOperatingModeStatic(
                _instance, _api, "SingleStep_C", "SingleStep", "SingleStep_CP");
            PlcSimAdvDriver.InvokeWithOptionalTimeout(_instance, "Run", 30_000u);
            WaitUntilFrozen(ct, timeoutMs: 5_000);
            _syncPointReached.Reset();
            Interlocked.Exchange(ref _lastSyncDeltaNs, 0);
            _plcTimeNs = 0;
            _cycleCount = 0;
            return new PlcStepOutcome(_plcTimeNs, _cycleCount, State);
        }, ct);
    }

    public Task PowerOffForSnapshotRestoreAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            PlcSimAdvDriver.InvokeWithOptionalTimeout(_instance, "PowerOff", 30_000u);
        }, ct);
    }

    public async Task PowerOnAfterSnapshotRestoreAsync(
        IReadOnlyList<string> dbFilters,
        bool includeNonHmiTags,
        CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            BootToCycleZero(ct);
        }, ct);

        await SyncTagListAsync(dbFilters, includeNonHmiTags, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (IsAttachedExternal)
        {
            _syncPointReached.Dispose();
            return;
        }

        await Task.Run(() =>
        {
            try { PlcSimAdvDriver.InvokeWithOptionalTimeout(_instance, "PowerOff", 15_000u); }
            catch (Exception ex) { _logger.LogDebug(ex, "PowerOff during dispose of {Name}", InstanceName); }

            try { _instance.GetType().GetMethod("UnregisterInstance", Type.EmptyTypes)?.Invoke(_instance, null); }
            catch (Exception ex) { _logger.LogDebug(ex, "UnregisterInstance during dispose of {Name}", InstanceName); }
        });
        _syncPointReached.Dispose();
    }

    private PlcScalarValue ReadSingleTag(string path)
    {
        var resolved = ResolveTagPath(path);
        var type = _instance.GetType();
        var readMethod = type.GetMethod("Read", [typeof(string)]);
        if (readMethod is not null)
        {
            var raw = readMethod.Invoke(_instance, [resolved]);
            return ConvertFromPlcsimDataValue(raw);
        }

        if (_tagTypeMap.TryGetValue(resolved, out var tagType))
        {
            return InvokeTypedRead(type, resolved, tagType);
        }

        throw new MissingMethodException("IInstance.Read(string) method not found in PLCSIM Advanced API.");
    }

    private PlcScalarValue InvokeTypedRead(Type instanceType, string resolvedPath, string tagType)
    {
        var t = tagType.ToUpperInvariant();
        object? Call(string methodName) =>
            instanceType.GetMethod(methodName, [typeof(string)])?.Invoke(_instance, [resolvedPath]);

        return t switch
        {
            "BOOL" => PlcScalarValue.FromBool(Convert.ToBoolean(Call("ReadBool"))),
            "INT8" or "SINT" => PlcScalarValue.FromInt64(Convert.ToInt64(Call("ReadInt8")), "SINT"),
            "INT16" or "INT" => PlcScalarValue.FromInt64(Convert.ToInt64(Call("ReadInt16")), "INT"),
            "INT32" or "DINT" or "TIME" => PlcScalarValue.FromInt64(Convert.ToInt64(Call("ReadInt32")), t),
            "INT64" or "LINT" or "LTIME" => PlcScalarValue.FromInt64(Convert.ToInt64(Call("ReadInt64")), t),
            "UINT8" or "BYTE" or "USINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(Call("ReadUInt8")), t),
            "UINT16" or "WORD" or "UINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(Call("ReadUInt16")), t),
            "UINT32" or "DWORD" or "UDINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(Call("ReadUInt32")), t),
            "UINT64" or "LWORD" or "ULINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(Call("ReadUInt64")), t),
            "FLOAT" or "REAL" => PlcScalarValue.FromDouble(Convert.ToDouble(Call("ReadFloat")), "REAL"),
            "DOUBLE" or "LREAL" => PlcScalarValue.FromDouble(Convert.ToDouble(Call("ReadDouble")), "LREAL"),
            "STRING" or "WSTRING" => PlcScalarValue.FromString(Convert.ToString(Call("ReadString")) ?? string.Empty, t),
            _ => throw new NotSupportedException($"Cannot read tag '{resolvedPath}' of type '{tagType}'.")
        };
    }

    private void WriteSingleTag(string path, PlcScalarValue value)
    {
        var resolved = ResolveTagPath(path);
        var type = _instance.GetType();

        // Always prefer the compiled PLC tag's authoritative type from TagInfos over generic client hints.
        var plcType = _tagTypeMap.TryGetValue(resolved, out var dt) ? dt.ToUpperInvariant() : string.Empty;
        var targetType = !string.IsNullOrEmpty(plcType) && plcType != "UNKNOWN"
            ? plcType
            : (value.IecTypeHint ?? string.Empty).ToUpperInvariant();

        var raw = value.RawValue;
        switch (targetType)
        {
            case "BOOL":
                InvokeTypedWrite(type, "WriteBool", resolved, Convert.ToBoolean(raw));
                return;
            case "INT8" or "SINT":
                InvokeTypedWrite(type, "WriteInt8", resolved, Convert.ToSByte(raw));
                return;
            case "INT16" or "INT":
                InvokeTypedWrite(type, "WriteInt16", resolved, Convert.ToInt16(raw));
                return;
            case "INT32" or "DINT" or "TIME":
                var i32 = value.Kind == PlcScalarKind.DurationNs
                    ? unchecked((int)(Convert.ToInt64(raw) / 1_000_000L))
                    : Convert.ToInt32(raw);
                InvokeTypedWrite(type, "WriteInt32", resolved, i32);
                return;
            case "INT64" or "LINT" or "LTIME":
                InvokeTypedWrite(type, "WriteInt64", resolved, Convert.ToInt64(raw));
                return;
            case "UINT8" or "BYTE" or "USINT":
                InvokeTypedWrite(type, "WriteUInt8", resolved, Convert.ToByte(raw));
                return;
            case "UINT16" or "WORD" or "UINT":
                InvokeTypedWrite(type, "WriteUInt16", resolved, Convert.ToUInt16(raw));
                return;
            case "UINT32" or "DWORD" or "UDINT":
                InvokeTypedWrite(type, "WriteUInt32", resolved, Convert.ToUInt32(raw));
                return;
            case "UINT64" or "LWORD" or "ULINT":
                InvokeTypedWrite(type, "WriteUInt64", resolved, Convert.ToUInt64(raw));
                return;
            case "FLOAT" or "REAL":
                InvokeTypedWrite(type, "WriteFloat", resolved, Convert.ToSingle(raw));
                return;
            case "DOUBLE" or "LREAL":
                InvokeTypedWrite(type, "WriteDouble", resolved, Convert.ToDouble(raw));
                return;
            case "STRING" or "WSTRING" or "CHAR" or "WCHAR":
                InvokeTypedWrite(type, "WriteString", resolved, Convert.ToString(raw) ?? string.Empty);
                return;
        }

        // Fallback when tag metadata wasn't cached
        switch (value.Kind)
        {
            case PlcScalarKind.Bool:
                InvokeTypedWrite(type, "WriteBool", resolved, Convert.ToBoolean(raw));
                return;
            case PlcScalarKind.Int64:
                InvokeTypedWrite(type, "WriteInt32", resolved, checked((int)Convert.ToInt64(raw)));
                return;
            case PlcScalarKind.UInt64:
                InvokeTypedWrite(type, "WriteUInt32", resolved, checked((uint)Convert.ToUInt64(raw)));
                return;
            case PlcScalarKind.Double:
                InvokeTypedWrite(type, "WriteDouble", resolved, Convert.ToDouble(raw));
                return;
            case PlcScalarKind.DurationNs:
                InvokeTypedWrite(type, "WriteInt32", resolved, unchecked((int)(Convert.ToInt64(raw) / 1_000_000L)));
                return;
            case PlcScalarKind.String:
                InvokeTypedWrite(type, "WriteString", resolved, Convert.ToString(raw) ?? string.Empty);
                return;
            default:
                throw new NotSupportedException($"Unsupported PlcScalarKind for write: {value.Kind}");
        }
    }

    private void InvokeTypedWrite<T>(Type instanceType, string methodName, string path, T val)
    {
        var method = instanceType.GetMethod(methodName, [typeof(string), typeof(T)]);
        if (method is null)
        {
            throw new MissingMethodException($"Method '{methodName}(string, {typeof(T).Name})' not found on {instanceType.FullName}.");
        }

        try
        {
            method.Invoke(_instance, [path, val]);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            var sample = string.Join(", ", _tagTypeMap.Keys.Take(6));
            throw new InvalidOperationException(
                $"PLCSIM Advanced {methodName}('{path}') failed: {tie.InnerException.Message} " +
                $"(cached tags: {_tagTypeMap.Count}; sample: [{sample}])",
                tie.InnerException);
        }
    }

    private static PlcScalarValue ConvertFromPlcsimDataValue(object? raw)
    {
        if (raw is null)
        {
            throw new InvalidOperationException("PLCSIM Advanced Read() returned null.");
        }

        var t = raw.GetType();
        var dataType = t.GetField("Type")?.GetValue(raw)?.ToString()
            ?? t.GetProperty("Type")?.GetValue(raw)?.ToString()
            ?? string.Empty;

        object? GetField(string name) => t.GetField(name)?.GetValue(raw) ?? t.GetProperty(name)?.GetValue(raw);

        return dataType.ToUpperInvariant() switch
        {
            "BOOL" => PlcScalarValue.FromBool(Convert.ToBoolean(GetField("Bool"))),
            "INT8" or "SINT" => PlcScalarValue.FromInt64(Convert.ToInt64(GetField("Int8")), "SINT"),
            "INT16" or "INT" => PlcScalarValue.FromInt64(Convert.ToInt64(GetField("Int16")), "INT"),
            "INT32" or "DINT" => PlcScalarValue.FromInt64(Convert.ToInt64(GetField("Int32")), "DINT"),
            "INT64" or "LINT" => PlcScalarValue.FromInt64(Convert.ToInt64(GetField("Int64")), "LINT"),
            "UINT8" or "BYTE" or "USINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(GetField("UInt8")), "BYTE"),
            "UINT16" or "WORD" or "UINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(GetField("UInt16")), "WORD"),
            "UINT32" or "DWORD" or "UDINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(GetField("UInt32")), "DWORD"),
            "UINT64" or "LWORD" or "ULINT" => PlcScalarValue.FromUInt64(Convert.ToUInt64(GetField("UInt64")), "LWORD"),
            "FLOAT" or "REAL" => PlcScalarValue.FromDouble(Convert.ToDouble(GetField("Float")), "REAL"),
            "DOUBLE" or "LREAL" => PlcScalarValue.FromDouble(Convert.ToDouble(GetField("Double")), "LREAL"),
            "STRING" or "WSTRING" => PlcScalarValue.FromString(Convert.ToString(GetField("String")) ?? string.Empty, "STRING"),
            _ => PlcScalarValue.FromString(raw.ToString() ?? string.Empty, dataType)
        };
    }

    private object ResolveTagListDetails(params string[] preferred)
    {
        var names = Enum.GetNames(_api.TagListDetailsEnum);
        foreach (var name in preferred)
        {
            var match = names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return Enum.Parse(_api.TagListDetailsEnum, match);
            }
        }
        return Enum.GetValues(_api.TagListDetailsEnum).GetValue(0)!;
    }

    private static string FormatDbFilter(string dbName)
    {
        var trimmed = dbName.Trim();
        return trimmed.StartsWith('"') ? trimmed : $"\"{trimmed}\"";
    }

    private void RefreshVirtualClock()
    {
        var sysTime = ReadProperty<DateTime?>("SystemTime");
        if (sysTime is not null && _plcTimeNs == 0)
        {
            _plcTimeNs = 0;
        }
    }

    private T? ReadProperty<T>(string propertyName)
    {
        var prop = _instance.GetType().GetProperty(propertyName);
        if (prop is null || !prop.CanRead) return default;
        var val = prop.GetValue(_instance);
        return val is T typed ? typed : default;
    }

    private void SetOptionalProperty(string propertyName, object value)
    {
        var prop = _instance.GetType().GetProperty(propertyName);
        if (prop is not null && prop.CanWrite)
        {
            prop.SetValue(_instance, value);
        }
    }

    private static PlcOperatingState MapOperatingState(string? stateName) =>
        (stateName ?? string.Empty).ToUpperInvariant() switch
        {
            var s when s.Contains("RUN") => PlcOperatingState.Run,
            var s when s.Contains("STOP") => PlcOperatingState.Stop,
            var s when s.Contains("BOOT") => PlcOperatingState.Booting,
            var s when s.Contains("START") => PlcOperatingState.Startup,
            var s when s.Contains("FREEZE") => PlcOperatingState.Freeze,
            var s when s.Contains("OFF") => PlcOperatingState.Off,
            _ => PlcOperatingState.Unspecified
        };
}
