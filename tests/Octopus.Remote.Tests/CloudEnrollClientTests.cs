using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class CloudEnrollClientTests
{
    private sealed class MemorySessionStore : IRelaySessionStore
    {
        public string? Value { get; private set; }
        public Task<string?> LoadAsync() => Task.FromResult(Value);
        public Task SaveAsync(string? value)
        {
            Value = value;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CloudHostEnrollsPreservesCloudKindAndReceivesPeerPublicKeys()
    {
        await using var relay = new FakeRelay();
        using var desktopId = DeviceIdentity.Create();
        using var cloudId = DeviceIdentity.Create();

        relay.AddDevice(desktopId.Id, "MacBook", "desktop", "ada", Convert.ToBase64String(desktopId.PublicKey.Bytes));
        var token = relay.IssueCloudEnrollToken("ada", "Free Cloud");

        var store = new MemorySessionStore();
        var session = new RelaySession(() => relay.Url, store, () => Task.FromResult(cloudId), "cloud");
        await session.EnrollCloudAsync(token, "My Cloud", TestContext.Current.CancellationToken);

        Assert.Equal("id-ada", session.Account?.Id);
        Assert.NotNull(store.Value);

        // Replaying the single-use enrollment token fails with Unauthorized.
        var replay = await Assert.ThrowsAsync<RelayException>(() =>
            RelayAccountClient.EnrollCloudAsync(new Uri(relay.Url), token, cloudId, "My Cloud", TestContext.Current.CancellationToken));
        Assert.Equal(RelayFailure.Unauthorized, replay.Failure);

        // Listing devices as the cloud host preserves kind="cloud" and exposes peer publicKey.
        var endpoint = await session.GetAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(endpoint);
        var devices = await RelayAccountClient.ListDevicesAsync(endpoint!, TestContext.Current.CancellationToken);

        var self = Assert.Single(devices, d => d.Id == cloudId.Id);
        Assert.Equal("cloud", self.Kind);
        Assert.True(self.Current);

        var desktop = Assert.Single(devices, d => d.Id == desktopId.Id);
        Assert.Equal(Convert.ToBase64String(desktopId.PublicKey.Bytes), desktop.PublicKey);
    }

    [Fact]
    public async Task RelayDialer_RetriesOn202StartingAndReportsWakeProgress_AndCloudClientParsesLifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var tunnelAttempts = 0;
        var activities = new ConcurrentQueue<(bool Busy, long LastInputAt)>();
        var hostRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostTunnelJoined = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deviceTunnelJoined = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cloudState = "hibernated";

        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().WaitAsync(serverCts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    var path = ctx.Request.Url!.AbsolutePath;
                    if (ctx.Request.IsWebSocketRequest && path == "/v1/host")
                    {
                        var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                        await ws.SendAsync(Encoding.UTF8.GetBytes($$"""{"type":"challenge","nonce":"{{nonce}}"}"""), WebSocketMessageType.Text, true, serverCts.Token);
                        var buf = new byte[4096];
                        var reg = await ws.ReceiveAsync(buf, serverCts.Token);
                        using var doc = JsonDocument.Parse(buf.AsMemory(0, reg.Count));
                        var pubKey = Convert.FromBase64String(doc.RootElement.GetProperty("publicKey").GetString()!);
                        var deviceId = DevicePublicKey.Parse(pubKey).DeviceId;
                        await ws.SendAsync(Encoding.UTF8.GetBytes($$"""{"type":"registered","deviceId":"{{deviceId}}"}"""), WebSocketMessageType.Text, true, serverCts.Token);
                        hostRegistered.TrySetResult();

                        while (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                        {
                            var msg = await ws.ReceiveAsync(buf, serverCts.Token);
                            if (msg.MessageType == WebSocketMessageType.Close) break;
                            using var mdoc = JsonDocument.Parse(buf.AsMemory(0, msg.Count));
                            if (mdoc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "activity")
                            {
                                activities.Enqueue((mdoc.RootElement.GetProperty("busy").GetBoolean(), mdoc.RootElement.GetProperty("lastInputAt").GetInt64()));
                            }
                        }
                        return;
                    }

                    if (ctx.Request.IsWebSocketRequest && path.StartsWith("/v1/tunnel/", StringComparison.Ordinal))
                    {
                        var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                        deviceTunnelJoined.TrySetResult(ws);
                        await Task.Delay(Timeout.Infinite, serverCts.Token);
                        return;
                    }

                    if (path == "/v1/tunnels" && ctx.Request.HttpMethod == "POST")
                    {
                        var attempt = Interlocked.Increment(ref tunnelAttempts);
                        if (attempt == 1)
                        {
                            ctx.Response.StatusCode = 202;
                            ctx.Response.Headers["Retry-After"] = "1";
                            await WriteJsonAsync(ctx.Response, """{"status":"starting","machineId":"cm_1","stage":"starting_container"}""");
                        }
                        else
                        {
                            ctx.Response.StatusCode = 201;
                            await WriteJsonAsync(ctx.Response, """{"tunnel":"0123456789abcdef0123456789abcdef"}""");
                        }
                        return;
                    }

                    if (path == "/v1/cloud/machines" && ctx.Request.HttpMethod == "GET")
                    {
                        await WriteJsonAsync(ctx.Response, $$"""{"enabled":true,"machines":[{"id":"cm_1","name":"My Cloud","planId":"free","previewSlug":"abc1234567","state":"{{cloudState}}","stage":"ready","online":true,"throttled":false,"agentBusy":false,"imageVersion":"img:1","plan":{"id":"free","name":"Free","cpuMilli":2000,"memoryMb":4096,"diskGb":20,"trafficGb":100,"idleMinutes":30,"publicPreview":false,"pool":"free","priceCents":0,"currency":"USD","period":"month","maxMachines":1,"available":true},"usage":{"period":"2026-11","rxBytes":100,"txBytes":200,"totalTrafficBytes":300,"trafficLimitBytes":107374182400,"cpuSeconds":1.5,"diskPeakBytes":4096,"diskLimitBytes":21474836480,"updatedAt":"2026-11-27T00:00:00Z"},"createdAt":"2026-11-27T00:00:00Z","updatedAt":"2026-11-27T00:00:00Z"}]}""");
                        return;
                    }

                    if (path == "/v1/cloud/machines/cm_1/start" && ctx.Request.HttpMethod == "POST")
                    {
                        cloudState = "starting";
                        ctx.Response.StatusCode = 202;
                        await WriteJsonAsync(ctx.Response, """{"machine":{"id":"cm_1","name":"My Cloud","planId":"free","previewSlug":"abc1234567","state":"starting","stage":"waiting_host","online":false,"throttled":false,"agentBusy":false,"imageVersion":"img:1","plan":{"id":"free","name":"Free","cpuMilli":2000,"memoryMb":4096,"diskGb":20,"trafficGb":100,"idleMinutes":30,"publicPreview":false,"pool":"free","priceCents":0,"currency":"USD","period":"month","maxMachines":1,"available":true},"usage":{"period":"2026-11","rxBytes":100,"txBytes":200,"totalTrafficBytes":300,"trafficLimitBytes":107374182400,"cpuSeconds":1.5,"diskPeakBytes":4096,"diskLimitBytes":21474836480,"updatedAt":"2026-11-27T00:00:00Z"},"createdAt":"2026-11-27T00:00:00Z","updatedAt":"2026-11-27T00:00:00Z"}}""");
                        return;
                    }

                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }, serverCts.Token);
            }
        }, serverCts.Token);

        try
        {
            var endpoint = RelayEndpoint.TryCreate($"http://127.0.0.1:{port}", "tok-123")!;

            // 1. RelayHostLink.ReportActivityAsync sends {"type":"activity","busy":...,"lastInputAt":...}
            using var hostId = DeviceIdentity.Create();
            var hostOnline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var hostLink = new RelayHostLink(endpoint, hostId, () => "Cloud Host", _ => Task.CompletedTask);
            hostLink.Changed += () => { if (hostLink.State == RelayLinkState.Online) hostOnline.TrySetResult(); };
            hostLink.Start();
            await hostOnline.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            var inputTime = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
            await hostLink.ReportActivityAsync(busy: true, inputTime, ct);

            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (activities.IsEmpty && DateTimeOffset.UtcNow < deadline) await Task.Delay(20, ct);
            Assert.True(activities.TryDequeue(out var reported));
            Assert.True(reported.Busy);
            Assert.Equal(inputTime.ToUnixTimeSeconds(), reported.LastInputAt);

            // 2. RelayDialer.ConnectAsync automatically retries after 202 Starting and reports CloudWakeProgress.
            CloudWakeProgress? wakeProgress = null;
            await using var transport = await RelayDialer.ConnectAsync(endpoint, hostId.Id, p => wakeProgress = p, ct);
            Assert.NotNull(wakeProgress);
            Assert.Equal("cm_1", wakeProgress!.MachineId);
            Assert.Equal("starting_container", wakeProgress.Stage);
            Assert.Equal(2, tunnelAttempts);

            // 3. RelayCloudClient lists and starts cloud machines.
            var listed = await RelayCloudClient.ListMachinesAsync(endpoint, ct);
            Assert.NotNull(listed);
            Assert.True(listed!.Enabled);
            var machine = Assert.Single(listed.Machines);
            Assert.Equal("cm_1", machine.Id);
            Assert.Equal(300, machine.Usage.TotalTrafficBytes);

            var started = await RelayCloudClient.StartMachineAsync(endpoint, "cm_1", ct);
            Assert.Equal("starting", started.State);
            Assert.Equal("waiting_host", started.Stage);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task RelayHostLink_ReceivesDeviceRemovedAndIdleWarning_AndCloudClientCreatesPreview()
    {
        var ct = TestContext.Current.CancellationToken;
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var deviceRemovedReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleWarningReceived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().WaitAsync(serverCts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    var path = ctx.Request.Url!.AbsolutePath;
                    if (ctx.Request.IsWebSocketRequest && path == "/v1/host")
                    {
                        var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                        await ws.SendAsync(Encoding.UTF8.GetBytes($$"""{"type":"challenge","nonce":"{{nonce}}"}"""), WebSocketMessageType.Text, true, serverCts.Token);
                        var buf = new byte[4096];
                        var reg = await ws.ReceiveAsync(buf, serverCts.Token);
                        using var doc = JsonDocument.Parse(buf.AsMemory(0, reg.Count));
                        var pubKey = Convert.FromBase64String(doc.RootElement.GetProperty("publicKey").GetString()!);
                        var deviceId = DevicePublicKey.Parse(pubKey).DeviceId;
                        await ws.SendAsync(Encoding.UTF8.GetBytes($$"""{"type":"registered","deviceId":"{{deviceId}}"}"""), WebSocketMessageType.Text, true, serverCts.Token);
                        await ws.SendAsync(Encoding.UTF8.GetBytes("""{"type":"device-removed","deviceId":"dev-revoked-01"}"""), WebSocketMessageType.Text, true, serverCts.Token);
                        await ws.SendAsync(Encoding.UTF8.GetBytes("""{"type":"idle-warning","secondsRemaining":240}"""), WebSocketMessageType.Text, true, serverCts.Token);
                        await Task.Delay(Timeout.Infinite, serverCts.Token);
                        return;
                    }

                    if (path == "/v1/cloud/machines/cm_1/previews" && ctx.Request.HttpMethod == "POST")
                    {
                        await WriteJsonAsync(ctx.Response, """{"machineId":"cm_1","port":5173,"url":"https://5173-abc.octo-preview.test/?t=1","hostOrPath":"5173-abc.octo-preview.test","expiresAt":"2026-11-29T12:00:00Z"}""");
                        return;
                    }

                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }, serverCts.Token);
            }
        }, serverCts.Token);

        try
        {
            var endpoint = RelayEndpoint.TryCreate($"http://127.0.0.1:{port}", "tok-123")!;
            using var hostId = DeviceIdentity.Create();
            await using var hostLink = new RelayHostLink(endpoint, hostId, () => "Cloud Host", _ => Task.CompletedTask);
            hostLink.DeviceRemoved += id => deviceRemovedReceived.TrySetResult(id);
            hostLink.IdleWarning += sec => idleWarningReceived.TrySetResult(sec);
            hostLink.Start();

            Assert.Equal("dev-revoked-01", await deviceRemovedReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(240, await idleWarningReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));

            var preview = await RelayCloudClient.CreatePreviewAsync(endpoint, "cm_1", 5173, ct);
            Assert.Equal(5173, preview.Port);
            Assert.Contains("5173-abc.octo-preview.test", preview.Url, StringComparison.Ordinal);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }
}
