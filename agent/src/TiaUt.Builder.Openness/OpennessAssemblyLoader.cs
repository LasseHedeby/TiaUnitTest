using System.Reflection;
using Microsoft.Win32;

namespace TiaUt.Builder.Openness;

/// <summary>
/// Dynamically locates and loads TIA Portal Openness assemblies (both V21 modular net48 DLLs
/// and V17-V20 monolithic Siemens.Engineering.dll) matching the target project's .apXX version.
/// Zero proprietary Siemens binaries are referenced at build time.
/// </summary>
internal sealed class OpennessAssemblyLoader
{
    private readonly string _apiDir;
    private readonly List<Assembly> _loadedAssemblies = new();

    public string ApiDirectory => _apiDir;
    public string DetectedVersion { get; }

    private OpennessAssemblyLoader(string apiDir, string detectedVersion)
    {
        _apiDir = apiDir;
        DetectedVersion = detectedVersion;
    }

    public static OpennessAssemblyLoader InitializeForProject(string projectFilePath, string? explicitApiDir = null)
    {
        var ext = Path.GetExtension(projectFilePath).ToLowerInvariant(); // e.g. ".ap21"
        var preferredMajor = ext.StartsWith(".ap") && int.TryParse(ext.Substring(3), out var v) ? v : 21;

        var apiDir = ResolveOpennessApiDir(preferredMajor, explicitApiDir);
        var loader = new OpennessAssemblyLoader(apiDir, $"V{preferredMajor}");

        AppDomain.CurrentDomain.AssemblyResolve += loader.OnAssemblyResolve;

        // V21 modular layout (Siemens.Engineering.Base.dll + Siemens.Engineering.Step7.dll)
        var v21Base = Path.Combine(apiDir, "Siemens.Engineering.Base.dll");
        var v21Step7 = Path.Combine(apiDir, "Siemens.Engineering.Step7.dll");
        var monolithic = Path.Combine(apiDir, "Siemens.Engineering.dll");

        if (File.Exists(v21Base))
        {
            loader._loadedAssemblies.Add(Assembly.LoadFrom(v21Base));
            if (File.Exists(v21Step7))
            {
                loader._loadedAssemblies.Add(Assembly.LoadFrom(v21Step7));
            }
            // Load any additional Siemens.Engineering*.dll present (e.g. Download / Safety)
            foreach (var extra in Directory.GetFiles(apiDir, "Siemens.Engineering*.dll"))
            {
                if (!loader._loadedAssemblies.Any(a => string.Equals(a.Location, extra, StringComparison.OrdinalIgnoreCase)))
                {
                    try { loader._loadedAssemblies.Add(Assembly.LoadFrom(extra)); } catch { /* optional module */ }
                }
            }
        }
        else if (File.Exists(monolithic))
        {
            loader._loadedAssemblies.Add(Assembly.LoadFrom(monolithic));
        }
        else
        {
            throw new FileNotFoundException(
                $"Neither Siemens.Engineering.Base.dll (V21) nor Siemens.Engineering.dll (V17-V20) found in '{apiDir}'.");
        }

        return loader;
    }

    public Type RequireType(string fullName)
    {
        foreach (var asm in _loadedAssemblies)
        {
            var t = asm.GetType(fullName, throwOnError: false);
            if (t is not null)
            {
                return t;
            }
        }

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(fullName, throwOnError: false);
            if (t is not null)
            {
                return t;
            }
        }

        throw new TypeLoadException($"Could not locate Openness type '{fullName}' in '{_apiDir}'.");
    }

    public Type? FindType(string fullName)
    {
        try { return RequireType(fullName); }
        catch { return null; }
    }

    private Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args)
    {
        var simpleName = new AssemblyName(args.Name).Name;
        if (string.IsNullOrEmpty(simpleName))
        {
            return null;
        }

        var candidate = Path.Combine(_apiDir, simpleName + ".dll");
        if (File.Exists(candidate))
        {
            return Assembly.LoadFrom(candidate);
        }

        // Also check parent PublicAPI directory for shared assemblies
        var parent = Directory.GetParent(_apiDir)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            var parentCandidate = Path.Combine(parent, simpleName + ".dll");
            if (File.Exists(parentCandidate))
            {
                return Assembly.LoadFrom(parentCandidate);
            }
        }

        return null;
    }

    private static string ResolveOpennessApiDir(int preferredMajor, string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir))
        {
            return Path.GetFullPath(explicitDir);
        }

        var envDir = Environment.GetEnvironmentVariable("TIAUT_OPENNESS_API_DIR");
        if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
        {
            return Path.GetFullPath(envDir);
        }

        // 1. Check standard TIA Portal installation folders matching the project version first, then descending V21..V17
        var versionsToTry = new List<int> { preferredMajor };
        foreach (var v in new[] { 21, 20, 19, 18, 17 })
        {
            if (!versionsToTry.Contains(v)) versionsToTry.Add(v);
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var v in versionsToTry)
        {
            var vRoot = Path.Combine(programFiles, "Siemens", "Automation", $"Portal V{v}", "PublicAPI", $"V{v}");
            var net48Sub = Path.Combine(vRoot, "net48");
            if (HasOpennessDll(net48Sub)) return net48Sub;
            if (HasOpennessDll(vRoot)) return vRoot;
        }

        // 2. Registry lookup (HKLM\SOFTWARE\Siemens\Automation\Openness\<Version>.0\PublicAPI)
        foreach (var v in versionsToTry)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Siemens\Automation\Openness\{v}.0\PublicAPI");
                if (key is null) continue;
                foreach (var subName in key.GetSubKeyNames().OrderByDescending(s => s))
                {
                    using var sub = key.OpenSubKey(subName);
                    var path = sub?.GetValue("Siemens.Engineering") as string
                        ?? sub?.GetValue("Siemens.Engineering.Base") as string;
                    if (!string.IsNullOrEmpty(path))
                    {
                        var dir = File.Exists(path) ? Path.GetDirectoryName(path) : path;
                        if (dir is not null && dir.Length > 0 && HasOpennessDll(dir))
                        {
                            return dir;
                        }
                    }
                }
            }
            catch
            {
                // Ignore registry access errors
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not locate TIA Portal Openness PublicAPI DLLs (preferred V{preferredMajor}). " +
            "Ensure TIA Portal Openness is installed or set TIAUT_OPENNESS_API_DIR.");
    }

    private static bool HasOpennessDll(string dir) =>
        Directory.Exists(dir) &&
        (File.Exists(Path.Combine(dir, "Siemens.Engineering.Base.dll")) ||
         File.Exists(Path.Combine(dir, "Siemens.Engineering.dll")));
}
