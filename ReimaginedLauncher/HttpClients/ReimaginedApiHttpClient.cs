using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ReimaginedLauncher.HttpClients.Models;
using ReimaginedLauncher.Utilities;

namespace ReimaginedLauncher.HttpClients;

public sealed record LadderBundleDownloadProgress(
    long BytesReceived,
    long TotalBytes,
    double Percentage,
    double BytesPerSecond,
    TimeSpan? EstimatedTimeRemaining);

public sealed partial class ReimaginedApiHttpClient
{
    private const string ApiBaseAddressEnvironmentVariable = "D2R_REIMAGINED_API_BASE_URL";
    internal static readonly Uri ProductionApiBaseAddress = new("https://api.d2r-reimagined.com/");
#if DEBUG
    private static readonly Uri DefaultApiBaseAddress = new("http://localhost:5000/");
#else
    private static readonly Uri DefaultApiBaseAddress = ProductionApiBaseAddress;
#endif
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    /// <summary>Deadline for the small JSON calls, which used to inherit it from the client.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A cosmetic must never make a player wait to start the game.</summary>
    private static readonly TimeSpan CosmeticSnapshotTimeout = TimeSpan.FromSeconds(4);

    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _scheduleGate = new(1, 1);
    private readonly Dictionary<Guid, (string Version, LadderResponse Policy)> _schedulePolicies = [];

    public ReimaginedApiHttpClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _httpClient.BaseAddress ??= ResolveApiBaseAddress();
        // A client-wide timeout also caps how long a response body may take to
        // read, which a package download cannot live with. Every short call
        // below sets its own deadline instead.
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("ReimaginedLauncher/1.0");
        LaunchDiagnostics.Log($"Reimagined API base address: {_httpClient.BaseAddress}");
    }

    /// <summary>The resolved API origin, for components that talk to it outside this client.</summary>
    public Uri BaseAddress => _httpClient.BaseAddress!;
    public Func<CancellationToken, Task<string?>>? AccessTokenProvider { get; set; }

    private async Task AuthorizeAsync(HttpRequestMessage request, CancellationToken token)
    {
        var accessToken = AccessTokenProvider is null ? null : await AccessTokenProvider(token);
        if (accessToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    public async Task<LadderLaunchSchedule> GetLadderLaunchScheduleAsync(
        CancellationToken cancellationToken = default)
    {
        await _scheduleGate.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CreateRequestTimeout(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, "ladders/schedule");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            await AuthorizeAsync(request, timeout.Token);
            using var response = await _httpClient.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            var schedule = await response.Content.ReadFromJsonAsync<LadderScheduleResponse>(JsonOptions, timeout.Token)
                ?? throw new InvalidDataException("The ladder schedule response was empty.");
            var receivedAt = Stopwatch.GetTimestamp();
            var available = schedule.Ladders.Where(entry => entry.IsPreview || (entry.EndDateUtc > schedule.ServerTimeUtc
                && entry.StartDateUtc <= schedule.ServerTimeUtc + LadderLaunchSchedule.PreloadWindow)).ToArray();
            foreach (var id in _schedulePolicies.Keys.Where(id => !available.Any(entry => entry.Id == id)).ToArray())
                _schedulePolicies.Remove(id);
            var ladders = new List<LadderResponse>();
            var live = new List<LadderResponse>();
            var preview = new List<LadderResponse>();
            foreach (var entry in available)
            {
                if (!_schedulePolicies.TryGetValue(entry.Id, out var cached) || cached.Version != entry.PolicyVersion)
                {
                    using var policyRequest = new HttpRequestMessage(HttpMethod.Get, $"ladders/{entry.Id}/client-policy");
                    policyRequest.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                    await AuthorizeAsync(policyRequest, timeout.Token);
                    using var policyResponse = await _httpClient.SendAsync(policyRequest, timeout.Token);
                    policyResponse.EnsureSuccessStatusCode();
                    if (!policyResponse.Headers.TryGetValues("X-Ladder-Policy-Version", out var versions)
                        || versions.SingleOrDefault() != entry.PolicyVersion)
                        throw new InvalidDataException("The ladder policy changed during refresh. Refresh the ladder and try again.");
                    var policy = await policyResponse.Content.ReadFromJsonAsync<LadderResponse>(JsonOptions, timeout.Token)
                        ?? throw new InvalidDataException("The ladder policy response was empty.");
                    if (policy.Id != entry.Id || policy.StartDateUtc != entry.StartDateUtc || policy.EndDateUtc != entry.EndDateUtc)
                        throw new InvalidDataException("The ladder policy does not match its schedule.");
                    cached = (entry.PolicyVersion, policy);
                    _schedulePolicies[entry.Id] = cached;
                }
                ladders.Add(cached.Policy);
                if (entry.IsLive) live.Add(cached.Policy);
                if (entry.IsPreview) preview.Add(cached.Policy);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new LadderLaunchSchedule(ladders, live, schedule.ServerTimeUtc + Stopwatch.GetElapsedTime(receivedAt), preview);
        }
        finally { _scheduleGate.Release(); }
    }

    public async Task<IReadOnlyList<LadderResponse>> GetActiveLaddersAsync(
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateRequestTimeout(cancellationToken);
        return await _httpClient.GetFromJsonAsync<List<LadderResponse>>(
            "ladders/active",
            JsonOptions,
            timeout.Token) ?? [];
    }

    public async Task<IReadOnlyList<LobbyRegionResponse>> GetLobbyRegionsAsync(
        Guid ladderId,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"lobby/ladders/{ladderId}/regions");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        await AuthorizeAsync(request, timeout.Token);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<LobbyRegionResponse>>(JsonOptions, timeout.Token) ?? [];
    }

    /// <summary>
    /// Tells the lobby which regions to create this player's games in, closest first.
    /// False when the API is too old to take them.
    /// </summary>
    public async Task<bool> SetLobbyRegionPreferenceAsync(
        Guid ladderId,
        IReadOnlyList<string> regionIds,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"lobby/ladders/{ladderId}/region-preference")
        {
            Content = JsonContent.Create(new { region_ids = regionIds })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>Null when the caller is not signed in as an admin.</summary>
    public async Task<IReadOnlyList<LobbyAdminServerResponse>?> GetLobbyAdminServersAsync(
        Guid ladderId,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"lobby/ladders/{ladderId}/servers");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        await AuthorizeAsync(request, timeout.Token);
        if (request.Headers.Authorization is null) return null;
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<LobbyAdminServerResponse>>(JsonOptions, timeout.Token) ?? [];
    }

    /// <summary>
    /// Per-call deadline for the short JSON requests. The client itself no
    /// longer sets one, because a client-wide timeout also applies while a
    /// package download is reading its response body.
    /// </summary>
    private static CancellationTokenSource CreateRequestTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        return timeout;
    }

    public async Task<byte[]> DownloadLadderBundleAsync(
        LadderBundleResponse bundle,
        IProgress<LadderBundleDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? cachePath = null)
    {
        var temporary = cachePath is null;
        cachePath ??= System.IO.Path.Combine(System.IO.Path.GetTempPath(), "reimagined-downloads", Guid.NewGuid().ToString("N"), "bundle.zip");
        try
        {
            var accessToken = AccessTokenProvider is null ? null : await AccessTokenProvider(cancellationToken);
            return await new LadderBundleDownloader(_httpClient, accessToken).DownloadAsync(bundle.DownloadPath,
                bundle.ArtifactSizeBytes, bundle.ArtifactSha256, cachePath, progress, cancellationToken);
        }
        finally
        {
            if (temporary)
            {
                var directory = System.IO.Path.GetDirectoryName(cachePath)!;
                if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, recursive: true);
            }
        }
    }

    public async Task DownloadLadderBundleToFileAsync(
        LadderBundleResponse bundle,
        string cachePath,
        IProgress<LadderBundleDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var accessToken = AccessTokenProvider is null ? null : await AccessTokenProvider(cancellationToken);
        await new LadderBundleDownloader(_httpClient, accessToken).DownloadToFileAsync(bundle.DownloadPath,
            bundle.ArtifactSizeBytes, bundle.ArtifactSha256, cachePath, progress, cancellationToken);
    }

    /// <summary>The bundle's signed manifest, byte for byte; the caller verifies it.</summary>
    public async Task<byte[]> GetLadderBundleManifestAsync(
        LadderBundleResponse bundle,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        using var request = new HttpRequestMessage(HttpMethod.Get, FilesUri(bundle, "manifest"));
        await AuthorizeAsync(request, timeout.Token);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (output.Length + read > LadderBundleFileDownloader.MaxManifestBytes)
                throw new InvalidDataException("The ladder bundle manifest exceeds its allowed size.");
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    /// <summary>One download URL per requested file, asked for in a single call.</summary>
    public async Task<IReadOnlyList<LadderBundleFileLink>> GetLadderBundleFileLinksAsync(
        LadderBundleResponse bundle,
        IReadOnlyList<string> sha256,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        using var request = new HttpRequestMessage(HttpMethod.Post, FilesUri(bundle, null))
        {
            Content = JsonContent.Create(new { sha256 }, options: JsonOptions)
        };
        await AuthorizeAsync(request, timeout.Token);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        var links = await response.Content.ReadFromJsonAsync<LadderBundleFileLinksResponse>(JsonOptions, timeout.Token)
            ?? throw new InvalidDataException("The ladder bundle file list response was empty.");
        return links.Files;
    }

    /// <summary>
    /// Fetches one file object into <paramref name="destination"/>, inflated and
    /// checked against <paramref name="sha256"/>.
    /// </summary>
    public async Task DownloadLadderBundleFileAsync(
        LadderBundleFileLink link,
        long sizeBytes,
        string destination,
        Action<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var accessToken = AccessTokenProvider is null ? null : await AccessTokenProvider(cancellationToken);
        await new LadderBundleFileDownloader(_httpClient, accessToken)
            .DownloadAsync(link.Url, link.Sha256, sizeBytes, destination, progress, cancellationToken);
    }

    private static string FilesUri(LadderBundleResponse bundle, string? leaf)
    {
        var path = bundle.FilesPath?.Trim().TrimStart('/').TrimEnd('/')
            ?? throw new InvalidOperationException("This ladder bundle has no per-file downloads.");
        return leaf is null ? path : path + "/" + leaf;
    }

    public async Task<byte[]> DownloadOptionalExtensionAsync(
        Guid ladderId,
        LadderAllowedExtensionResponse extension,
        IProgress<LadderBundleProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!LadderOptionalExtensionService.CanDownload(extension))
            throw new InvalidOperationException("This optional file is not available for download.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"ladders/{ladderId}/optional-extensions/{extension.Id}/download");
        await AuthorizeAsync(request, token);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length != extension.SizeBytes)
            throw new System.IO.InvalidDataException("The optional file changed on the server. Refresh the ladder and try again.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new System.IO.MemoryStream();
        var buffer = new byte[81920];
        var watch = Stopwatch.StartNew();
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + read > extension.SizeBytes)
                throw new System.IO.InvalidDataException("The optional file exceeded its approved size.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            var percent = output.Length * 100d / extension.SizeBytes!.Value;
            progress?.Report(new LadderBundleProgress($"Downloading {extension.FileName}...", percent,
                $"{output.Length / 1048576d:F1} / {extension.SizeBytes.Value / 1048576d:F1} MiB | {percent:F0}% | {output.Length / Math.Max(watch.Elapsed.TotalSeconds, .001) / 1048576d:F1} MiB/s"));
        }
        var bytes = output.ToArray();
        LadderOptionalExtensionService.VerifyDownload(extension, bytes);
        return bytes;
    }

    public async Task DownloadLadderD2RLoaderAsync(
        Guid ladderId,
        LadderD2RLoaderResponse loader,
        string destinationPath,
        IProgress<D2RLoaderInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        LadderLoaderType? expectedKind = null)
    {
        var kind = expectedKind ?? loader.Kind;
        var label = D2RLoaderInstallerService.DisplayName(kind);
        if (!D2RLoaderInstallerService.IsValidPin(loader, kind))
            throw new InvalidOperationException($"This ladder's {label} build is not available for download.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        var requestPath = !string.IsNullOrWhiteSpace(loader.DownloadPath)
                          && loader.DownloadPath.StartsWith($"/ladders/{ladderId}/", StringComparison.OrdinalIgnoreCase)
            ? loader.DownloadPath.TrimStart('/')
            : kind == LadderLoaderType.ReimaginedLoader
                ? $"ladders/{ladderId}/loader/download"
                : $"ladders/{ladderId}/d2rloader/download";
        using var request = new HttpRequestMessage(HttpMethod.Get, requestPath);
        await AuthorizeAsync(request, token);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length != loader.SizeBytes)
            throw new System.IO.InvalidDataException($"The {label} download changed on the server. Refresh the ladder and try again.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new System.IO.FileStream(destinationPath, System.IO.FileMode.Create,
            System.IO.FileAccess.Write, System.IO.FileShare.None, 81920, useAsync: true);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            received += read;
            if (received > loader.SizeBytes)
                throw new System.IO.InvalidDataException($"The {label} download exceeded its published size.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            progress?.Report(new D2RLoaderInstallProgress($"Downloading {label} {loader.Version}...", received * 100d / loader.SizeBytes));
        }
        if (received != loader.SizeBytes
            || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), loader.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new System.IO.InvalidDataException($"The {label} download failed its SHA-256 check.");
    }

    public async Task<LadderLaunchTicketResponse> CreateLadderLaunchTicketAsync(
        Guid ladderId,
        LadderBundleResponse bundle,
        string launcherVersion,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"ladders/{ladderId}/launch-ticket")
        {
            Content = JsonContent.Create(new
            {
                bundleId = bundle.Id,
                bundleRevision = bundle.Revision,
                launcherVersion,
                artifactSha256 = bundle.ArtifactSha256
            }, options: JsonOptions)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LadderLaunchTicketResponse>(JsonOptions, timeout.Token)
               ?? throw new InvalidOperationException("The API returned an empty ladder launch ticket response.");
    }

    /// <summary>
    /// A staff member's local d2rds test session. Throws with the API's own words
    /// when it refuses: 404 means the API has staff testing off, 403 that the
    /// account is not an Admin or Moderator.
    /// </summary>
    public async Task<StaffTestSessionResponse> StartStaffTestSessionAsync(
        string launcherVersion,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "staff-test/session")
        {
            Content = JsonContent.Create(new { launcherVersion }, options: JsonOptions)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            throw new InvalidOperationException(response.StatusCode switch
            {
                HttpStatusCode.NotFound => "This API has staff test sessions off (StaffTesting:Enabled). They are on in Development.",
                HttpStatusCode.Forbidden => "Local d2rds tests are for Admin and Moderator accounts.",
                HttpStatusCode.Unauthorized => "Sign in again to start a local d2rds test.",
                _ => $"The API refused the staff test session ({(int)response.StatusCode}): {body}"
            });
        }

        return await response.Content.ReadFromJsonAsync<StaffTestSessionResponse>(JsonOptions, timeout.Token)
               ?? throw new InvalidOperationException("The API returned an empty staff test session.");
    }

    /// <summary>
    /// The local mod's excel tables (a zip) for the caller's staff test ladder, so
    /// the API reads its saves with the tables they were made with.
    /// </summary>
    public async Task UploadStaffTestTablesAsync(
        byte[] tablesZip,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "staff-test/tables")
        {
            Content = new ByteArrayContent(tablesZip)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            throw new InvalidOperationException($"The API refused the local mod's tables ({(int)response.StatusCode}): {body}");
        }
    }

    /// <summary>
    /// Mints a game-session token with the launcher's own user token. Returns
    /// null when the endpoint answers 404 - an API that predates game tokens -
    /// so the caller can fall back; every other failure throws.
    /// </summary>
    public async Task<GameTokenResponse?> CreateGameTokenAsync(
        string userAccessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/launcher/game-token")
        {
            Content = new ByteArrayContent([])
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userAccessToken);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var minted = await response.Content.ReadFromJsonAsync<GameTokenResponse>(JsonOptions, timeout.Token);
        if (minted is null || string.IsNullOrWhiteSpace(minted.AccessToken))
        {
            throw new InvalidDataException("The API returned an empty game token response.");
        }

        return minted;
    }

    /// <summary>
    /// The player's cosmetics page selections, signed for this launch. Null when
    /// there is no snapshot to have: an API without the route, cosmetics off or
    /// unconfigured, or anything else that goes wrong. The game must start
    /// regardless, so this never throws and waits a few seconds at most; the
    /// supporter-mtx plugin fetches one itself on joining a game if this returns null.
    /// </summary>
    public async Task<string?> GetCosmeticSnapshotAsync(string gameToken, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "cosmetics/mtx/me/snapshot");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gameToken);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CosmeticSnapshotTimeout);
            using var response = await _httpClient.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                LaunchDiagnostics.Log($"cosmetic snapshot: the API answered {(int)response.StatusCode}; the game fetches one itself.");
                return null;
            }

            var snapshot = await response.Content.ReadFromJsonAsync<CosmeticSnapshotResponse>(JsonOptions, timeout.Token);
            return IsCosmeticSnapshotToken(snapshot?.Token) ? snapshot!.Token : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            LaunchDiagnostics.Log($"cosmetic snapshot: unavailable for this launch ({exception.GetType().Name}); the game fetches one itself.");
            return null;
        }
    }

    private sealed record CosmeticSnapshotResponse(string? Token);

    /// <summary>
    /// base64url "." base64url, at the plugins' size limit. Anything else is dropped
    /// here: a value the session file refuses to write would block a ladder launch.
    /// </summary>
    internal static bool IsCosmeticSnapshotToken(string? token)
    {
        return token is { Length: > 2 and <= 400 }
               && token.Count(c => c == '.') == 1
               && token.All(c => c is '.' or '-' or '_' || char.IsAsciiLetterOrDigit(c));
    }

    /// <summary>Revokes a game-session token, authenticated with that token itself.</summary>
    public async Task RevokeGameTokenAsync(
        string gameToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/launcher/game-token/revoke")
        {
            Content = new ByteArrayContent([])
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gameToken);
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
    }

    public async Task<LauncherTokenResponse?> ExchangeLauncherCodeAsync(
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.PostAsJsonAsync(
            "auth/launcher/token",
            new { code, codeVerifier, redirectUri },
            JsonOptions,
            timeout.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LauncherTokenResponse>(
            JsonOptions,
            timeout.Token);
    }

    public async Task<LauncherTokenResponse?> RefreshLauncherSessionAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.PostAsJsonAsync(
            "auth/launcher/refresh",
            new { refreshToken },
            JsonOptions,
            timeout.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LauncherTokenResponse>(
            JsonOptions,
            timeout.Token);
    }

    public async Task RevokeLauncherSessionAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateRequestTimeout(cancellationToken);
        using var response = await _httpClient.PostAsJsonAsync(
            "auth/launcher/revoke",
            new { refreshToken },
            JsonOptions,
            timeout.Token);
        response.EnsureSuccessStatusCode();
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static Uri ResolveApiBaseAddress()
    {
        var configuredAddress = Environment.GetEnvironmentVariable(ApiBaseAddressEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(configuredAddress))
        {
            return DefaultApiBaseAddress;
        }

        configuredAddress = configuredAddress.Trim().TrimEnd('/') + "/";
        if (Uri.TryCreate(configuredAddress, UriKind.Absolute, out var address)
            && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps))
        {
            return address;
        }

        LaunchDiagnostics.Log(
            $"Ignoring invalid {ApiBaseAddressEnvironmentVariable} value and using {DefaultApiBaseAddress}.");
        return DefaultApiBaseAddress;
    }
}
