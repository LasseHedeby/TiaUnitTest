using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace TiaUt.Agent.Core.Services;

/// <summary>
/// Content-addressed SHA-256 store for VSMC (.vsmc.zip) archives with zip-slip protection.
/// </summary>
public sealed class VsmcArtifactStore
{
    private readonly string _cacheDir;
    private readonly long _maxArchiveBytes;
    private readonly ILogger<VsmcArtifactStore> _logger;

    public VsmcArtifactStore(
        string cacheDir,
        ILogger<VsmcArtifactStore> logger,
        long maxArchiveBytes = 256L * 1024 * 1024)
    {
        _cacheDir = Path.GetFullPath(cacheDir);
        _maxArchiveBytes = maxArchiveBytes;
        _logger = logger;
        Directory.CreateDirectory(_cacheDir);
    }

    public (bool Exists, long SizeBytes) TryGetArtifact(string sha256)
    {
        var normalized = NormalizeSha256(sha256);
        var path = GetArtifactPath(normalized);
        if (!File.Exists(path))
        {
            return (false, 0);
        }

        return (true, new FileInfo(path).Length);
    }

    public string GetArtifactPath(string sha256)
    {
        var normalized = NormalizeSha256(sha256);
        return Path.Combine(_cacheDir, $"{normalized}.vsmc.zip");
    }

    public FileStream OpenArtifactReadStream(string sha256)
    {
        var path = GetArtifactPath(sha256);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"VSMC artifact '{sha256}' not found in cache.");
        }
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
    }

    /// <summary>
    /// Packs a flushed PLCSIM Advanced VSMC directory into a deterministic .vsmc.zip inside the cache.
    /// </summary>
    public async Task<(string Sha256, long SizeBytes)> PackDirectoryToArtifactAsync(
        string sourceDirectory,
        CancellationToken ct = default)
    {
        var src = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(src))
        {
            throw new DirectoryNotFoundException($"VSMC directory not found: '{src}'.");
        }

        var files = Directory.GetFiles(src, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"Flushed VSMC directory '{src}' contains no files.");
        }

        var tempZip = Path.Combine(_cacheDir, $"pack-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(src, file).Replace('\\', '/');
                    var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                    entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    await using var es = entry.Open();
                    await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                    await fs.CopyToAsync(es, ct);
                }
            }

            string sha256;
            long sizeBytes;
            await using (var fs = new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
            {
                sizeBytes = fs.Length;
                var hashBytes = await SHA256.HashDataAsync(fs, ct);
                sha256 = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            var finalPath = GetArtifactPath(sha256);
            File.Move(tempZip, finalPath, overwrite: true);
            _logger.LogInformation("Packed VSMC directory into artifact {Sha256} ({Bytes} bytes, {Files} files)", sha256, sizeBytes, files.Count);
            return (sha256, sizeBytes);
        }
        catch
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { /* ignore */ }
            }
            throw;
        }
    }

    public async Task<(string Sha256, long SizeBytes)> SaveArtifactStreamAsync(
        string expectedSha256,
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        CancellationToken ct = default)
    {
        var normalizedExpected = string.IsNullOrWhiteSpace(expectedSha256)
            ? null
            : NormalizeSha256(expectedSha256);

        var tempFile = Path.Combine(_cacheDir, $"upload-{Guid.NewGuid():N}.tmp");
        long totalBytes = 0;
        string actualSha256;

        try
        {
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var fs = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await foreach (var chunk in chunks.WithCancellation(ct))
                {
                    if (chunk.IsEmpty)
                    {
                        continue;
                    }

                    totalBytes += chunk.Length;
                    if (totalBytes > _maxArchiveBytes)
                    {
                        throw new InvalidOperationException(
                            $"VSMC archive exceeds maximum allowed size of {_maxArchiveBytes} bytes.");
                    }

                    hasher.AppendData(chunk.Span);
                    await fs.WriteAsync(chunk, ct);
                }

                actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }

            if (normalizedExpected is not null && !string.Equals(actualSha256, normalizedExpected, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"SHA-256 mismatch for uploaded VSMC archive: expected {normalizedExpected}, got {actualSha256}.");
            }

            // Validate archive integrity before moving into cache.
            ValidateZipArchive(tempFile);

            var finalPath = GetArtifactPath(actualSha256);
            File.Move(tempFile, finalPath, overwrite: true);
            _logger.LogInformation("Cached VSMC artifact {Sha256} ({Bytes} bytes)", actualSha256, totalBytes);
            return (actualSha256, totalBytes);
        }
        catch
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { /* best-effort cleanup */ }
            }
            throw;
        }
    }

    /// <summary>
    /// Extracts a cached VSMC zip into an isolated target directory with strict zip-slip validation.
    /// </summary>
    public void ExtractToCleanDirectory(string sha256, string targetDirectory)
    {
        var archivePath = GetArtifactPath(sha256);
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException($"VSMC artifact '{sha256}' not found in cache. Upload it first.");
        }

        var fullTarget = Path.GetFullPath(targetDirectory);
        if (Directory.Exists(fullTarget))
        {
            Directory.Delete(fullTarget, recursive: true);
        }
        Directory.CreateDirectory(fullTarget);

        var targetPrefix = fullTarget.EndsWith(Path.DirectorySeparatorChar)
            ? fullTarget
            : fullTarget + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(fullTarget, entry.FullName));
            if (!destinationPath.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(destinationPath, fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Zip-slip path traversal detected in VSMC archive entry: '{entry.FullName}'.");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destinationPath);
            }
            else
            {
                var parent = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                entry.ExtractToFile(destinationPath, overwrite: true);
            }
        }
    }

    private static void ValidateZipArchive(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count == 0)
        {
            throw new InvalidDataException("Uploaded VSMC archive is empty.");
        }
    }

    private static string NormalizeSha256(string sha256)
    {
        var trimmed = sha256.Trim().ToLowerInvariant();
        if (trimmed.Length != 64 || !trimmed.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
        {
            throw new ArgumentException($"Invalid SHA-256 digest: '{sha256}'.", nameof(sha256));
        }
        return trimmed;
    }
}
