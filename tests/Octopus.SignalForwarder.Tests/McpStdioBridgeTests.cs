using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Octopus.SignalForwarder.Tests;

public sealed class McpStdioBridgeTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string? Auth, string Body)> Received { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Received.Add((request.Headers.Authorization?.ToString(), body));
            return respond(request);
        }
    }

    [Fact]
    public async Task Forwards_ndjson_requests_with_bearer_token_and_swallows_202_notifications()
    {
        var handler = new FakeHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("id", out _))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", Encoding.UTF8, "application/json"),
            };
        });

        var input = """
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            """;
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(input + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            [McpStdioBridge.TokenVariable] = "secret-token-123",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, handler, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        Assert.Equal(2, handler.Received.Count);
        Assert.Equal("Bearer secret-token-123", handler.Received[0].Auth);

        var lines = Encoding.UTF8.GetString(stdout.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.Contains("\"ok\":true", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Emits_jsonrpc_error_when_gateway_returns_http_error_for_request()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"tools/list"}""" + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            [McpStdioBridge.TokenVariable] = "bad",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, handler, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        var output = Encoding.UTF8.GetString(stdout.ToArray()).Trim();
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(7, doc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32000, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Rejects_cli_token_argument_missing_env_token_and_non_loopback_endpoint()
    {
        const string ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n";

        var handler1 = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
                [McpStdioBridge.TokenVariable] = "synthetic-env-token",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp", "--token", "synthetic-arg-token"], env, stdin, stdout, handler1, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(handler1.Received);
        }

        var handler1Eq = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
                [McpStdioBridge.TokenVariable] = "synthetic-env-token",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp", "--token=synthetic-arg-token"], env, stdin, stdout, handler1Eq, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(handler1Eq.Received);
        }

        var handler2 = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, handler2, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(handler2.Received);
        }

        var handler3 = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "https://example.invalid/mcp",
                [McpStdioBridge.TokenVariable] = "synthetic-env-token",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, handler3, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(handler3.Received);
        }
    }

    [Fact]
    public async Task Default_http_client_does_not_follow_3xx_redirects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var redirectTarget = new TcpListener(IPAddress.Loopback, 0);
        redirectTarget.Start();
        var targetPort = ((IPEndPoint)redirectTarget.LocalEndpoint).Port;
        var targetHit = false;
        var targetTask = Task.Run(async () =>
        {
            try
            {
                using var client = await redirectTarget.AcceptTcpClientAsync(ct);
                targetHit = true;
                using var stream = client.GetStream();
                var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 39\r\nConnection: close\r\n\r\n{\"jsonrpc\":\"2.0\",\"id\":9,\"result\":true}");
                await stream.WriteAsync(ok, ct);
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }, ct);

        using var gateway = new TcpListener(IPAddress.Loopback, 0);
        gateway.Start();
        var gatewayPort = ((IPEndPoint)gateway.LocalEndpoint).Port;
        var gatewayTask = Task.Run(async () =>
        {
            using var client = await gateway.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            var buf = new byte[4096];
            _ = await stream.ReadAsync(buf, ct);
            var redirect = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{targetPort}/steal\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(redirect, ct);
        }, ct);

        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""" + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = $"http://127.0.0.1:{gatewayPort}/mcp",
            [McpStdioBridge.TokenVariable] = "synthetic-redirect-token",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, handler: null, ct);
        await gatewayTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        redirectTarget.Stop();
        await targetTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(0, code);
        Assert.False(targetHit);
        var output = Encoding.UTF8.GetString(stdout.ToArray()).Trim();
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(9, doc.RootElement.GetProperty("id").GetInt32());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(-32000, error.GetProperty("code").GetInt32());
        Assert.Contains("307", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Emits_jsonrpc_error_when_gateway_returns_3xx_status_for_request()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect));
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""" + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            [McpStdioBridge.TokenVariable] = "placeholder",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, handler, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        Assert.Single(handler.Received);
        var output = Encoding.UTF8.GetString(stdout.ToArray()).Trim();
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(9, doc.RootElement.GetProperty("id").GetInt32());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(-32000, error.GetProperty("code").GetInt32());
        Assert.Contains("307", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Default_http_handler_disables_proxy_and_auto_redirect()
    {
        using var handler = McpStdioBridge.CreateDefaultHandler();

        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task SignalEnvironment_case_insensitive_comparer_supports_windows_style_lookup_for_mcp_bridge()
    {
        var raw = new System.Collections.Hashtable
        {
            ["octopus_collab_url"] = "http://127.0.0.1:45678/mcp",
            ["Octopus_Collab_Token"] = "synthetic-win-token",
            ["octopus_item_id"] = "item-win-1",
        };
        var sigEnv = SignalEnvironment.FromProcessVariables(raw, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("item-win-1", sigEnv.ItemId);

        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", Encoding.UTF8, "application/json"),
        });
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n"));
        using var stdout = new MemoryStream();

        var code = await McpStdioBridge.RunAsync(["--mcp"], sigEnv.All, stdin, stdout, handler, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        var received = Assert.Single(handler.Received);
        Assert.Equal("Bearer synthetic-win-token", received.Auth);
    }
}
