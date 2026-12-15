using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using APZZ.Core.Interfaces;

namespace APZZ.Data;

/// <summary>
/// Thread-safe, atomic JSON file store for local workstation preferences, optimization runs,
/// backup metadata, and audit caches (zero SQLite dependency; central licensing lives in PostgreSQL).
/// </summary>
public sealed class LocalJsonStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileLocks = new(StringComparer.OrdinalIgnoreCase);

    public string StateDirectory { get; }
    public string StateManifestPath { get; }

    public LocalJsonStore(IAppPathProvider pathProvider)
    {
        StateManifestPath = pathProvider.DatabasePath;
        StateDirectory = Path.Combine(pathProvider.AppDataDirectory, "State");
        Directory.CreateDirectory(pathProvider.AppDataDirectory);
        Directory.CreateDirectory(StateDirectory);
    }

    public string GetFilePath(string name) => Path.Combine(StateDirectory, $"{name}.json");

    public async Task<T> ReadAsync<T>(string name, Func<T> defaultFactory, CancellationToken cancellationToken = default)
    {
        var filePath = GetFilePath(name);
        var gate = FileLocks.GetOrAdd(filePath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(filePath))
            {
                return defaultFactory();
            }

            var json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return defaultFactory();
            }

            return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? defaultFactory();
        }
        catch
        {
            return defaultFactory();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task WriteAsync<T>(string name, T value, CancellationToken cancellationToken = default)
    {
        var filePath = GetFilePath(name);
        var gate = FileLocks.GetOrAdd(filePath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteFileAtomicAsync(filePath, value, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<TResult> UpdateAsync<T, TResult>(
        string name,
        Func<T> defaultFactory,
        Func<T, (T NextState, TResult Result)> mutator,
        CancellationToken cancellationToken = default)
    {
        var filePath = GetFilePath(name);
        var gate = FileLocks.GetOrAdd(filePath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            T current;
            if (File.Exists(filePath))
            {
                var raw = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
                current = string.IsNullOrWhiteSpace(raw)
                    ? defaultFactory()
                    : (JsonSerializer.Deserialize<T>(raw, JsonOptions) ?? defaultFactory());
            }
            else
            {
                current = defaultFactory();
            }

            var (nextState, result) = mutator(current);
            await WriteFileAtomicAsync(filePath, nextState, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    public Task WriteManifestAsync(object manifest, CancellationToken cancellationToken = default) =>
        WriteFileAtomicAsync(StateManifestPath, manifest, cancellationToken);

    private static async Task WriteFileAtomicAsync<T>(string filePath, T value, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(value, JsonOptions);
        var tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tmpPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tmpPath, filePath, overwrite: true);
    }
}
