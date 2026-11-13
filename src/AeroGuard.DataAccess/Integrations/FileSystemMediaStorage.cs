using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AeroGuard.Business.Media;

namespace AeroGuard.DataAccess.Integrations;

public class MediaStorageOptions
{
    public const string Section = "MediaStorage";

    /// <summary>Absolute directory outside the application content/web root. Configured per machine (user-secrets).</summary>
    public string RootPath { get; set; } = string.Empty;
}

/// <summary>
/// Private local-disk storage. Keys are server-generated (no client names), resolved strictly under RootPath,
/// and never returned to clients. Originals are written once and not overwritten.
/// </summary>
public partial class FileSystemMediaStorage : IMediaStorage
{
    private readonly string _root;

    public FileSystemMediaStorage(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Path.IsPathFullyQualified(rootPath))
            throw new InvalidOperationException("MediaStorage:RootPath must be an absolute directory (user-secrets/environment).");
        _root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(_root, "staging"));
        Directory.CreateDirectory(Path.Combine(_root, "work"));
    }

    public async Task<StagedUpload> StageAsync(Stream source, long maxBytes, CancellationToken ct)
    {
        var tempKey = $"staging/{Guid.NewGuid():N}.part";
        var path = Resolve(tempKey);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var header = new byte[MediaInspector.HeaderLength];
        var headerFilled = 0;
        long total = 0;
        var buffer = new byte[81920];

        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    await output.DisposeAsync();
                    File.Delete(path);
                    return new StagedUpload(tempKey, total, [], [], Exceeded: true);
                }
                if (headerFilled < header.Length)
                {
                    var take = Math.Min(read, header.Length - headerFilled);
                    Array.Copy(buffer, 0, header, headerFilled, take);
                    headerFilled += take;
                }
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }

        return new StagedUpload(tempKey, total, sha.GetHashAndReset(), header[..headerFilled], Exceeded: false);
    }

    public Stream OpenStaged(StagedUpload staged) => OpenRead(staged.TempKey);

    public Task PromoteAsync(StagedUpload staged, string finalKey, CancellationToken ct)
    {
        var target = Resolve(finalKey);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(Resolve(staged.TempKey), target, overwrite: false); // originals are never overwritten
        return Task.CompletedTask;
    }

    public void DiscardStaged(StagedUpload staged) => Delete(staged.TempKey);

    public async Task<(long Size, byte[] Sha256)> ImportFileAsync(string localPath, string finalKey, CancellationToken ct)
    {
        var target = Resolve(finalKey);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using (var input = File.OpenRead(localPath))
        await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await input.CopyToAsync(output, ct);
        await using var verify = File.OpenRead(target);
        return (verify.Length, await SHA256.HashDataAsync(verify, ct));
    }

    public Stream OpenRead(string key) => new FileStream(Resolve(key), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);

    public string GetLocalPath(string key) => Resolve(key);

    public string CreateWorkDirectory()
    {
        var path = Resolve($"work/{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public void Delete(string key)
    {
        var path = Resolve(key);
        if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>Path-traversal guard: only server-generated key shapes, and the result must stay under the root.</summary>
    private string Resolve(string key)
    {
        if (!KeyPattern().IsMatch(key) || key.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid storage key.");
        var full = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid storage key.");
        return full;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9/._-]{0,199}$")]
    private static partial Regex KeyPattern();
}
