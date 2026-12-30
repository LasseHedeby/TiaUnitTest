using System.Text.Json;

namespace TiaUt.Agent.Core.Services;

/// <summary>
/// Persists build_key -> vsmc_sha256 mappings so unchanged SCL/project inputs skip TIA Portal builds.
/// </summary>
public sealed class BuildCacheStore
{
    private readonly string _indexPath;
    private readonly VsmcArtifactStore _artifactStore;
    private readonly object _lock = new();
    private Dictionary<string, string> _map;

    public BuildCacheStore(string dataDir, VsmcArtifactStore artifactStore)
    {
        Directory.CreateDirectory(dataDir);
        _indexPath = Path.Combine(dataDir, "build-cache.json");
        _artifactStore = artifactStore;
        _map = LoadIndex();
    }

    public (bool Hit, string? VsmcSha256, long SizeBytes) TryGet(string buildKey)
    {
        if (string.IsNullOrWhiteSpace(buildKey))
        {
            return (false, null, 0);
        }

        string? vsmcSha;
        lock (_lock)
        {
            if (!_map.TryGetValue(buildKey.Trim().ToLowerInvariant(), out vsmcSha))
            {
                return (false, null, 0);
            }
        }

        var (exists, size) = _artifactStore.TryGetArtifact(vsmcSha);
        if (!exists)
        {
            return (false, null, 0);
        }

        return (true, vsmcSha, size);
    }

    public void Put(string buildKey, string vsmcSha256)
    {
        if (string.IsNullOrWhiteSpace(buildKey) || string.IsNullOrWhiteSpace(vsmcSha256))
        {
            return;
        }

        lock (_lock)
        {
            _map[buildKey.Trim().ToLowerInvariant()] = vsmcSha256.Trim().ToLowerInvariant();
            var json = JsonSerializer.Serialize(_map, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_indexPath, json);
        }
    }

    private Dictionary<string, string> LoadIndex()
    {
        if (!File.Exists(_indexPath))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_indexPath));
            return data is not null
                ? new Dictionary<string, string>(data, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
