using System.Net;
using System.Text;
using Octopus.Sandbox.Signals;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class SandboxSignalBridgeTests
{
    [Fact]
    public async Task Bridge_ForwardsAuthenticatedEnvelope_AndRejectsInvalidTokenOrPath()
    {
        var received = new List<string>();
        using var bridge = new SandboxSignalBridge((bytes, _) =>
        {
            received.Add(Encoding.UTF8.GetString(bytes));
            return Task.CompletedTask;
        });

        Assert.True(bridge.Start("/tmp/fake.sock", "secret-token-xyz", IPAddress.Loopback));
        Assert.True(bridge.IsRunning);
        Assert.True(bridge.Port > 0);
        Assert.Contains($":{bridge.Port}/signal", bridge.ContainerUrl);

        using var http = new HttpClient();
        var baseUrl = $"http://127.0.0.1:{bridge.Port}";

        // Invalid token -> 401
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/signal")
        {
            Content = new StringContent("""{"agent":"claude","channel":"hook"}""", Encoding.UTF8, "application/json"),
        })
        {
            badReq.Headers.TryAddWithoutValidation(SandboxSignalBridge.TokenHeader, "wrong-token");
            using var badRes = await http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badRes.StatusCode);
            Assert.Empty(received);
        }

        // Wrong path -> 404
        using (var notFoundReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/other")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        })
        {
            notFoundReq.Headers.TryAddWithoutValidation(SandboxSignalBridge.TokenHeader, "secret-token-xyz");
            using var notFoundRes = await http.SendAsync(notFoundReq);
            Assert.Equal(HttpStatusCode.NotFound, notFoundRes.StatusCode);
        }

        // Valid token -> 204 and forwarded with trailing newline
        using (var okReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/signal")
        {
            Content = new StringContent("""{"token":"secret-token-xyz","agent":"claude","channel":"hook","item":"i1"}""", Encoding.UTF8, "application/json"),
        })
        {
            okReq.Headers.TryAddWithoutValidation(SandboxSignalBridge.TokenHeader, "secret-token-xyz");
            using var okRes = await http.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.NoContent, okRes.StatusCode);
        }

        var forwarded = Assert.Single(received);
        Assert.EndsWith("\n", forwarded);
        Assert.Contains("\"agent\":\"claude\"", forwarded);
    }
}
