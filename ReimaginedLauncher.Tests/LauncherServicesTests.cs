using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ReimaginedLauncher.HttpClients;
using ReimaginedLauncher.HttpClients.Models;
using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class LauncherServicesTests
{
    [Fact]
    public async Task ViewsShareTheApiClientThatSignInAuthorizes()
    {
        var services = new ServiceCollection();
        Program.AddLauncherServices(services);
        using var provider = services.BuildServiceProvider();

        var authentication = provider.GetRequiredService<LauncherAuthenticationService>();
        authentication.SaveSettingsAsync = _ => Task.CompletedTask;
        authentication.ReadScopedRefreshTokenAsync = (_, _) => Task.FromResult<string?>(null);
        authentication.WriteScopedRefreshTokenAsync = (_, _, _) => Task.CompletedTask;
        await authentication.InitializeAsync(new AppSettings());

        // LaunchView resolves its own client; it must be the one sign-in wired up.
        var viewClient = provider.GetRequiredService<ReimaginedApiHttpClient>();
        Assert.NotNull(viewClient.AccessTokenProvider);
        Assert.Same(viewClient, provider.GetRequiredService<ReimaginedApiHttpClient>());
    }

    [Fact]
    public async Task ConcurrentInitializeAndGetAccessTokenRefreshSessionOnlyOnce()
    {
        var refreshCount = 0;
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var httpClient = new HttpClient(new StubMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal("/auth/launcher/refresh", request.RequestUri?.AbsolutePath);
            Interlocked.Increment(ref refreshCount);
            await releaseRefresh.Task.WaitAsync(cancellationToken);
            return CreateJsonResponse(CreateTokenResponse("access-1", "refresh-2", "DeckardCain"));
        }))
        {
            BaseAddress = ReimaginedApiHttpClient.ProductionApiBaseAddress
        };

        var apiClient = new ReimaginedApiHttpClient(httpClient);
        var auth = new LauncherAuthenticationService(apiClient)
        {
            SaveSettingsAsync = _ => Task.CompletedTask
        };
        var settings = new AppSettings { D2RReimaginedRefreshToken = "refresh-1" };
        auth.BindSettings(settings);

        var initTask = auth.InitializeAsync(settings);
        var tokenTask = auth.GetAccessTokenAsync();
        releaseRefresh.SetResult();

        await Task.WhenAll(initTask, tokenTask);

        Assert.Equal(1, refreshCount);
        Assert.Equal("access-1", await tokenTask);
        Assert.Equal("DeckardCain", auth.CurrentUser?.DisplayName);
        Assert.Equal("refresh-2", settings.D2RReimaginedRefreshToken);
    }

    [Fact]
    public async Task SignInRestoresCachedRefreshTokenBeforeOpeningBrowser()
    {
        var browserOpened = false;
        using var httpClient = new HttpClient(new StubMessageHandler((request, _) =>
        {
            Assert.Equal("/auth/launcher/refresh", request.RequestUri?.AbsolutePath);
            return Task.FromResult(CreateJsonResponse(CreateTokenResponse("access-cached", "refresh-next", "Tyrael")));
        }))
        {
            BaseAddress = ReimaginedApiHttpClient.ProductionApiBaseAddress
        };

        var apiClient = new ReimaginedApiHttpClient(httpClient);
        var auth = new LauncherAuthenticationService(apiClient)
        {
            SaveSettingsAsync = _ => Task.CompletedTask,
            BrowserOpener = _ => browserOpened = true
        };
        var settings = new AppSettings { D2RReimaginedRefreshToken = "refresh-cached" };
        auth.BindSettings(settings);

        var user = await auth.SignInAsync();

        Assert.False(browserOpened);
        Assert.Equal("Tyrael", user.DisplayName);
        Assert.True(auth.IsSignedIn);
    }

    [Fact]
    public async Task SignInHandlesBrowserPreconnectAndFaviconBeforeOAuthCallback()
    {
        using var httpClient = new HttpClient(new StubMessageHandler((request, _) =>
        {
            Assert.Equal("/auth/launcher/token", request.RequestUri?.AbsolutePath);
            return Task.FromResult(CreateJsonResponse(CreateTokenResponse("access-oauth", "refresh-oauth", "Akara")));
        }))
        {
            BaseAddress = ReimaginedApiHttpClient.ProductionApiBaseAddress
        };

        var apiClient = new ReimaginedApiHttpClient(httpClient);
        Uri? capturedAuthorizeUri = null;
        var auth = new LauncherAuthenticationService(apiClient)
        {
            SaveSettingsAsync = _ => Task.CompletedTask,
            BrowserOpener = uri =>
            {
                capturedAuthorizeUri = uri;
                _ = Task.Run(() => SimulateBrowserCallbackWithPreconnectAndFaviconAsync(uri));
            }
        };
        auth.BindSettings(new AppSettings());

        var user = await auth.SignInAsync();

        Assert.NotNull(capturedAuthorizeUri);
        Assert.Equal("Akara", user.DisplayName);
        Assert.Equal("Akara", auth.CurrentUser?.DisplayName);
    }

    [Fact]
    public async Task SignInWritesErrorHtmlToCallbackSocketWhenTokenExchangeFails()
    {
        using var httpClient = new HttpClient(new StubMessageHandler((_, _) =>
            throw new HttpRequestException("Simulated connection failure to API")))
        {
            BaseAddress = ReimaginedApiHttpClient.ProductionApiBaseAddress
        };

        var apiClient = new ReimaginedApiHttpClient(httpClient);
        var callbackResponseTask = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = new LauncherAuthenticationService(apiClient)
        {
            SaveSettingsAsync = _ => Task.CompletedTask,
            BrowserOpener = uri =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var html = await SendOAuthCallbackAsync(uri);
                        callbackResponseTask.TrySetResult(html);
                    }
                    catch (Exception ex)
                    {
                        callbackResponseTask.TrySetException(ex);
                    }
                });
            }
        };
        auth.BindSettings(new AppSettings());

        await Assert.ThrowsAsync<HttpRequestException>(() => auth.SignInAsync());
        var browserResponse = await callbackResponseTask.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("HTTP/1.1 200 OK", browserResponse);
        Assert.Contains("Sign-in failed", browserResponse);
    }

    [Fact]
    public async Task LocalAndProductionSessionsUseSeparateRefreshTokenStorage()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "launcher-auth-tokens-" + Guid.NewGuid().ToString("N"));
        var tokenStorePath = Path.Combine(tempDir, "auth-tokens.json");
        try
        {
            var settings = new AppSettings { D2RReimaginedRefreshToken = "prod-refresh-1" };
            var settingsSaveCount = 0;

            using var localHttp = new HttpClient(new StubMessageHandler(async (request, ct) =>
            {
                if (request.RequestUri?.AbsolutePath == "/auth/launcher/token")
                {
                    return CreateJsonResponse(CreateTokenResponse("local-access-1", "local-refresh-1", "LocalHero"));
                }

                Assert.Equal("/auth/launcher/refresh", request.RequestUri?.AbsolutePath);
                var body = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("local-refresh-1", body);
                return CreateJsonResponse(CreateTokenResponse("local-access-2", "local-refresh-2", "LocalHero"));
            }))
            {
                BaseAddress = new Uri("http://localhost:5000/")
            };

            var localAuth = new LauncherAuthenticationService(new ReimaginedApiHttpClient(localHttp))
            {
                SaveSettingsAsync = _ =>
                {
                    settingsSaveCount++;
                    return Task.CompletedTask;
                },
                ReadScopedRefreshTokenAsync = (origin, ct) => ScopedRefreshTokenStore.ReadAsync(tokenStorePath, origin, ct),
                WriteScopedRefreshTokenAsync = (origin, token, ct) => ScopedRefreshTokenStore.WriteAsync(tokenStorePath, origin, token, ct),
                BrowserOpener = uri => _ = Task.Run(() => SendOAuthCallbackAsync(uri))
            };
            localAuth.BindSettings(settings);

            // Local init must not try to refresh with the production token from settings.json.
            await localAuth.InitializeAsync(settings);
            Assert.False(localAuth.IsSignedIn);
            Assert.Equal("prod-refresh-1", settings.D2RReimaginedRefreshToken);

            // Signing in locally stores the local token in the scoped file without touching settings.json.
            var localUser = await localAuth.SignInAsync();
            Assert.Equal("LocalHero", localUser.DisplayName);
            Assert.Equal("prod-refresh-1", settings.D2RReimaginedRefreshToken);
            Assert.Equal(0, settingsSaveCount);

            // Raw file on disk must not store the refresh token in plaintext.
            var rawStoreJson = await File.ReadAllTextAsync(tokenStorePath);
            Assert.DoesNotContain("local-refresh-1", rawStoreJson, StringComparison.Ordinal);

            // Production launcher still restores its own session from settings.json.
            using var prodHttp = new HttpClient(new StubMessageHandler(async (request, ct) =>
            {
                Assert.Equal("/auth/launcher/refresh", request.RequestUri?.AbsolutePath);
                var body = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("prod-refresh-1", body);
                return CreateJsonResponse(CreateTokenResponse("prod-access-2", "prod-refresh-2", "ProdHero"));
            }))
            {
                BaseAddress = ReimaginedApiHttpClient.ProductionApiBaseAddress
            };

            var prodAuth = new LauncherAuthenticationService(new ReimaginedApiHttpClient(prodHttp))
            {
                SaveSettingsAsync = _ =>
                {
                    settingsSaveCount++;
                    return Task.CompletedTask;
                },
                ReadScopedRefreshTokenAsync = (_, _) => throw new InvalidOperationException("Production should not read scoped store."),
                WriteScopedRefreshTokenAsync = (_, _, _) => throw new InvalidOperationException("Production should not write scoped store.")
            };

            await prodAuth.InitializeAsync(settings);
            Assert.Equal("ProdHero", prodAuth.CurrentUser?.DisplayName);
            Assert.Equal("prod-refresh-2", settings.D2RReimaginedRefreshToken);
            Assert.Equal(1, settingsSaveCount);

            // Next local launch restores from the scoped file and rotates only the local token.
            using var localHttp2 = new HttpClient(new StubMessageHandler(async (request, ct) =>
            {
                Assert.Equal("/auth/launcher/refresh", request.RequestUri?.AbsolutePath);
                var body = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("local-refresh-1", body);
                return CreateJsonResponse(CreateTokenResponse("local-access-2", "local-refresh-2", "LocalHero"));
            }))
            {
                BaseAddress = new Uri("http://localhost:5000/")
            };

            var localAuth2 = new LauncherAuthenticationService(new ReimaginedApiHttpClient(localHttp2))
            {
                SaveSettingsAsync = _ =>
                {
                    settingsSaveCount++;
                    return Task.CompletedTask;
                },
                ReadScopedRefreshTokenAsync = (origin, ct) => ScopedRefreshTokenStore.ReadAsync(tokenStorePath, origin, ct),
                WriteScopedRefreshTokenAsync = (origin, token, ct) => ScopedRefreshTokenStore.WriteAsync(tokenStorePath, origin, token, ct)
            };

            await localAuth2.InitializeAsync(settings);
            Assert.Equal("LocalHero", localAuth2.CurrentUser?.DisplayName);
            Assert.Equal("prod-refresh-2", settings.D2RReimaginedRefreshToken);
            Assert.Equal("local-refresh-2", await ScopedRefreshTokenStore.ReadAsync(tokenStorePath, "http://localhost:5000"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ScopedRefreshTokenStoreIsolatesMultipleNonProductionOrigins()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "launcher-auth-origins-" + Guid.NewGuid().ToString("N"));
        var tokenStorePath = Path.Combine(tempDir, "auth-tokens.json");
        try
        {
            await ScopedRefreshTokenStore.WriteAsync(tokenStorePath, "http://localhost:5000", "local-token");
            await ScopedRefreshTokenStore.WriteAsync(tokenStorePath, "https://staging-api.d2r-reimagined.com", "staging-token");

            Assert.Equal("local-token", await ScopedRefreshTokenStore.ReadAsync(tokenStorePath, "http://localhost:5000"));
            Assert.Equal("staging-token", await ScopedRefreshTokenStore.ReadAsync(tokenStorePath, "https://staging-api.d2r-reimagined.com"));

            await ScopedRefreshTokenStore.WriteAsync(tokenStorePath, "http://localhost:5000", null);

            Assert.Null(await ScopedRefreshTokenStore.ReadAsync(tokenStorePath, "http://localhost:5000"));
            Assert.Equal("staging-token", await ScopedRefreshTokenStore.ReadAsync(tokenStorePath, "https://staging-api.d2r-reimagined.com"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ApiOriginKeyNormalizesDefaultPortsAndTrailingSlashes()
    {
        Assert.Equal("https://api.d2r-reimagined.com", LauncherAuthenticationService.GetApiOriginKey(new Uri("https://api.d2r-reimagined.com/")));
        Assert.Equal("https://api.d2r-reimagined.com", LauncherAuthenticationService.GetApiOriginKey(new Uri("https://API.D2R-REIMAGINED.COM:443")));
        Assert.Equal("http://localhost:5000", LauncherAuthenticationService.GetApiOriginKey(new Uri("http://localhost:5000/")));
        Assert.True(LauncherAuthenticationService.IsProductionApiOrigin(new Uri("https://api.d2r-reimagined.com:443/")));
        Assert.False(LauncherAuthenticationService.IsProductionApiOrigin(new Uri("http://localhost:5000/")));
    }

    private static async Task SimulateBrowserCallbackWithPreconnectAndFaviconAsync(Uri authorizeUri)
    {
        var query = ParseQueryString(authorizeUri.Query);
        var redirectUri = new Uri(query["redirect_uri"]);
        var state = query["state"];

        // 1. Browser speculative preconnect that closes without sending bytes.
        using (var preconnect = new TcpClient())
        {
            await preconnect.ConnectAsync(IPAddress.Loopback, redirectUri.Port);
        }

        // 2. Browser request for /favicon.ico before or alongside callback.
        using (var faviconClient = new TcpClient())
        {
            await faviconClient.ConnectAsync(IPAddress.Loopback, redirectUri.Port);
            await using var stream = faviconClient.GetStream();
            var req = Encoding.ASCII.GetBytes("GET /favicon.ico HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(req);
            await stream.FlushAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var faviconResp = await reader.ReadToEndAsync();
            Assert.Contains("404 Not Found", faviconResp);
        }

        // 3. Actual /oauth/callback request.
        var callbackResponse = await SendOAuthCallbackAsync(authorizeUri);
        Assert.Contains("Launcher connected", callbackResponse);
    }

    private static async Task<string> SendOAuthCallbackAsync(Uri authorizeUri)
    {
        var query = ParseQueryString(authorizeUri.Query);
        var redirectUri = new Uri(query["redirect_uri"]);
        var state = query["state"];

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, redirectUri.Port);
        await using var stream = client.GetStream();
        var requestText = $"GET /oauth/callback?code=test-code&state={Uri.EscapeDataString(state)} HTTP/1.1\r\nHost: 127.0.0.1:{redirectUri.Port}\r\nConnection: close\r\n\r\n";
        var requestBytes = Encoding.ASCII.GetBytes(requestText);
        await stream.WriteAsync(requestBytes);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            dict[WebUtility.UrlDecode(kv[0])] = kv.Length == 2 ? WebUtility.UrlDecode(kv[1]) : string.Empty;
        }

        return dict;
    }

    private static LauncherTokenResponse CreateTokenResponse(string accessToken, string refreshToken, string displayName)
    {
        return new LauncherTokenResponse(
            accessToken,
            DateTime.UtcNow.AddHours(1),
            refreshToken,
            DateTime.UtcNow.AddDays(30),
            new ReimaginedUserResponse(
                Guid.NewGuid(),
                "user@example.com",
                displayName,
                null,
                null,
                null,
                ["Player"],
                DateTime.UtcNow));
    }

    private static HttpResponseMessage CreateJsonResponse<T>(T payload)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                Encoding.UTF8,
                "application/json")
        };
    }

    private sealed class StubMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => responder(request, cancellationToken);
    }
}
