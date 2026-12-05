using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ReimaginedLauncher.Generators;

namespace ReimaginedLauncher.Utilities;

/// <summary>
/// Persists encrypted refresh tokens keyed by normalized API origin for non-production
/// endpoints so local/staging sessions never overwrite the production token in settings.json.
/// </summary>
internal static class ScopedRefreshTokenStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static string DefaultFilePath =>
        Path.Combine(SettingsManager.AppDirectoryPath, "auth-tokens.json");

    public static Task<string?> ReadAsync(string originKey, CancellationToken cancellationToken = default)
        => ReadAsync(DefaultFilePath, originKey, cancellationToken);

    internal static async Task<string?> ReadAsync(
        string filePath,
        string originKey,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var tokens = await ReadMapCoreAsync(filePath, cancellationToken);
            if (!tokens.TryGetValue(originKey, out var stored))
            {
                return null;
            }

            return SecretProtector.Unprotect(stored);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static Task WriteAsync(string originKey, string? refreshToken, CancellationToken cancellationToken = default)
        => WriteAsync(DefaultFilePath, originKey, refreshToken, cancellationToken);

    internal static async Task WriteAsync(
        string filePath,
        string originKey,
        string? refreshToken,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var fileExists = File.Exists(filePath);
            var tokens = fileExists
                ? await ReadMapCoreAsync(filePath, cancellationToken)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                if (!tokens.Remove(originKey) && !fileExists)
                {
                    return;
                }
            }
            else
            {
                var protectedToken = SecretProtector.Protect(refreshToken);
                if (string.IsNullOrWhiteSpace(protectedToken))
                {
                    return;
                }

                tokens[originKey] = protectedToken;
            }

            await WriteMapCoreAsync(filePath, tokens, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<Dictionary<string, string>> ReadMapCoreAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await using var stream = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 4096,
                        FileOptions.Asynchronous);
                    using var reader = new StreamReader(stream);
                    var json = await reader.ReadToEndAsync(cancellationToken);
                    var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    return raw is null
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
                }
                catch (IOException) when (attempt < 3)
                {
                    await Task.Delay(50 * (attempt + 1), cancellationToken);
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LaunchDiagnostics.LogException($"Could not read scoped auth tokens from '{filePath}'", exception);
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static async Task WriteMapCoreAsync(
        string filePath,
        Dictionary<string, string> tokens,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(tokens, SerializerOptions.Indented);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous))
            {
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(json.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, filePath, overwrite: true);
                    break;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < 3)
                {
                    await Task.Delay(50 * (attempt + 1), cancellationToken);
                }
            }
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
