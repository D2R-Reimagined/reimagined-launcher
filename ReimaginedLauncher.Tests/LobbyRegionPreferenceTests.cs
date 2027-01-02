using System.Net;
using System.Text.Json;
using ReimaginedLauncher.HttpClients;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class LobbyRegionPreferenceTests
{
    private static readonly Guid LadderId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public async Task TheRegionsAreSentInOrderAsTheSignedInPlayer()
    {
        var handler = new RecordingHandler(HttpStatusCode.NoContent);
        var client = new ReimaginedApiHttpClient(new HttpClient(handler));

        Assert.True(await client.SetLobbyRegionPreferenceAsync(LadderId, ["na-east", "eu-west"], "user-token"));

        Assert.Equal(HttpMethod.Put, handler.Method);
        Assert.EndsWith($"/lobby/ladders/{LadderId}/region-preference", handler.Uri!.AbsolutePath);
        Assert.Equal("Bearer user-token", handler.Authorization);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal(["na-east", "eu-west"],
            body.RootElement.GetProperty("region_ids").EnumerateArray().Select(region => region.GetString()!));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task AnApiWithoutTheRouteIsNotAnError(HttpStatusCode status)
    {
        var client = new ReimaginedApiHttpClient(new HttpClient(new RecordingHandler(status)));

        Assert.False(await client.SetLobbyRegionPreferenceAsync(LadderId, ["na-east"], "user-token"));
    }

    [Fact]
    public async Task OtherFailuresThrow()
    {
        var client = new ReimaginedApiHttpClient(new HttpClient(new RecordingHandler(HttpStatusCode.ServiceUnavailable)));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.SetLobbyRegionPreferenceAsync(LadderId, ["na-east"], "user-token"));
    }

    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status);
        }
    }
}
