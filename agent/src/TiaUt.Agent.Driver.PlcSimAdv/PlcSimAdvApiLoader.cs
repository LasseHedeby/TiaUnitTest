using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Versioning;

namespace TiaUt.Agent.Driver.PlcSimAdv;

/// <summary>
/// Dynamically locates and loads Siemens.Simatic.Simulation.Runtime.Api.x64.dll from the local
/// S7-PLCSIM Advanced installation (preferring V8.0+) without referencing proprietary DLLs at build time.
/// </summary>
internal sealed class PlcSimAdvApiContext
{
    private readonly PlcSimAdvLoadContext _loadContext;

    public Assembly ApiAssembly { get; }
    public string DllPath { get; }
    public string DetectedVersion { get; }

    public Type RuntimeManagerType { get; }
    public Type CpuTypeEnum { get; }
    public Type TagListDetailsEnum { get; }
    public Type OperatingStateEnum { get; }
    public Type? OperatingModeEnum { get; }

    private PlcSimAdvApiContext(
        PlcSimAdvLoadContext loadContext,
        Assembly apiAssembly,
        string dllPath,
        string detectedVersion)
    {
        _loadContext = loadContext;
        ApiAssembly = apiAssembly;
        DllPath = dllPath;
        DetectedVersion = detectedVersion;

        RuntimeManagerType = apiAssembly.GetType("Siemens.Simatic.Simulation.Runtime.SimulationRuntimeManager")
            ?? throw new InvalidOperationException("SimulationRuntimeManager type not found in PLCSIM Advanced API DLL.");

        CpuTypeEnum = apiAssembly.GetType("Siemens.Simatic.Simulation.Runtime.ECPUType")
            ?? throw new InvalidOperationException("ECPUType enum not found in PLCSIM Advanced API DLL.");

        TagListDetailsEnum = apiAssembly.GetType("Siemens.Simatic.Simulation.Runtime.ETagListDetails")
            ?? throw new InvalidOperationException("ETagListDetails enum not found in PLCSIM Advanced API DLL.");

        OperatingStateEnum = apiAssembly.GetType("Siemens.Simatic.Simulation.Runtime.EOperatingState")
            ?? throw new InvalidOperationException("EOperatingState enum not found in PLCSIM Advanced API DLL.");

        OperatingModeEnum = apiAssembly.GetType("Siemens.Simatic.Simulation.Runtime.EOperatingMode");
    }

    [SupportedOSPlatform("windows")]
    public static PlcSimAdvApiContext Load(string? explicitDllOrDirPath = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "PLCSIM Advanced driver requires Windows (x64). Use --driver mock on Linux/macOS.");
        }

        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException(
                "TiaUt.Agent.Host must run as a 64-bit (x64) process to load Siemens.Simatic.Simulation.Runtime.Api.x64.dll.");
        }

        var dllPath = ResolveApiDllPath(explicitDllOrDirPath);
        var loadContext = new PlcSimAdvLoadContext(dllPath);
        var assembly = loadContext.LoadFromAssemblyPath(dllPath);
        var version = assembly.GetName().Version?.ToString() ?? "unknown";
        return new PlcSimAdvApiContext(loadContext, assembly, dllPath, version);
    }

    private static string ResolveApiDllPath(string? explicitPath)
    {
        const string dllName = "Siemens.Simatic.Simulation.Runtime.Api.x64.dll";

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var candidate = Directory.Exists(explicitPath)
                ? Path.Combine(explicitPath, dllName)
                : explicitPath;
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
            throw new FileNotFoundException($"Specified PLCSIM Advanced API DLL not found: '{candidate}'.");
        }

        var envPath = Environment.GetEnvironmentVariable("TIAUT_PLCSIM_API_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            var candidate = Directory.Exists(envPath) ? Path.Combine(envPath, dllName) : envPath;
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        var searchRoots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86), "Siemens", "PLCSIMADV", "API"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "Siemens", "PLCSIMADV", "API"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Siemens", "Automation", "PLCSIMADV", "API"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Siemens", "Automation", "PLCSIMADV", "API")
        }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var apiRoot in searchRoots)
        {
            if (!Directory.Exists(apiRoot))
            {
                continue;
            }

            // Prefer highest API version directory (e.g., 8.0 > 7.0 > 6.0)
            var candidates = Directory.GetDirectories(apiRoot)
                .OrderByDescending(d => Version.TryParse(Path.GetFileName(d).TrimStart('V', 'v'), out var v) ? v : new Version(0, 0))
                .Select(d => Path.Combine(d, dllName))
                .Where(File.Exists)
                .ToList();

            if (candidates.Count > 0)
            {
                return candidates[0];
            }

            var direct = Path.Combine(apiRoot, dllName);
            if (File.Exists(direct))
            {
                return direct;
            }
        }

        throw new FileNotFoundException(
            $"Could not locate {dllName} in any standard Siemens path ({string.Join("; ", searchRoots)}). " +
            "Install S7-PLCSIM Advanced V8.0+ or pass --plcsim-api-path <path> / set TIAUT_PLCSIM_API_PATH.");
    }

    private sealed class PlcSimAdvLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _baseDir;

        public PlcSimAdvLoadContext(string mainAssemblyPath) : base("PlcSimAdvApi", isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
            _baseDir = Path.GetDirectoryName(mainAssemblyPath) ?? string.Empty;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is not null ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (path is not null)
            {
                return LoadUnmanagedDllFromPath(path);
            }

            var sibling = Path.Combine(_baseDir, unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName
                : unmanagedDllName + ".dll");
            return File.Exists(sibling) ? LoadUnmanagedDllFromPath(sibling) : IntPtr.Zero;
        }
    }
}
