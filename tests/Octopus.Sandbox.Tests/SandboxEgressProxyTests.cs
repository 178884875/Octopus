using System.Net;
using System.Net.Sockets;
using System.Text;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Sandbox.Security;
using Octopus.Storage;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class SandboxEgressProxyTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.1.100", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("140.82.121.4", false)]
    public void IsBlockedPrivateOrLocalIp_ClassifiesCorrectly(string ipText, bool expectedBlocked)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedBlocked, SandboxEgressProxy.IsBlockedPrivateOrLocalIp(ip));
    }

    [Theory]
    [InlineData("github.com", new string[0], true)]
    [InlineData("github.com", new[] { "github.com" }, true)]
    [InlineData("GITHUB.COM", new[] { "github.com" }, true)]
    [InlineData("api.github.com", new[] { "github.com" }, false)]
    [InlineData("registry.npmjs.org", new[] { "*.npmjs.org" }, true)]
    [InlineData("npmjs.org", new[] { "*.npmjs.org" }, true)]
    [InlineData("evil-npmjs.org", new[] { "*.npmjs.org" }, false)]
    [InlineData("api.anthropic.com", new[] { "github.com", "*.anthropic.com" }, true)]
    [InlineData("evil.example", new[] { "github.com", "*.anthropic.com" }, false)]
    public void IsHostAllowedByDomains_MatchesExactAndWildcardRules(string host, string[] rules, bool expected)
    {
        Assert.Equal(expected, SandboxEgressProxy.IsHostAllowedByDomains(host, rules));
    }

    [Fact]
    public async Task ConnectRequests_BlockLocalMetadataPrivateAndDisallowedDomains()
    {
        using var proxy = new SandboxEgressProxy();
        Assert.True(proxy.Start(allowedDomains: ["github.com", "*.npmjs.org"], bindAddress: IPAddress.Loopback));
        Assert.True(proxy.IsRunning);
        Assert.True(proxy.Port > 0);

        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "127.0.0.1:80"));
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "localhost:8080"));
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "host.docker.internal:5000"));
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "169.254.169.254:80"));
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "10.0.0.5:443"));
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "evil.example:443"));
    }

    [Fact]
    public void BuildInstanceSpec_InjectsEgressProxyEnv_UnderEgressOnlyPolicy()
    {
        using var proxy = new SandboxEgressProxy();
        var profile = new SandboxProfile
        {
            Id = "egress-profile",
            ProviderKind = SandboxProviderKind.Docker,
            NetworkPolicy = SandboxNetworkPolicy.EgressOnly,
            AllowedDomains = ["github.com", "*.npmjs.org"],
        };
        var store = new InMemorySandboxStore(new SandboxesDocument { Profiles = [profile] });
        var secrets = new MemorySecretStore();

        var project = new Project
        {
            Id = "proj-1",
            Name = "demo",
            Path = "/tmp/octo-egress-demo",
            Sandbox = new ProjectSandboxConfig
            {
                Enabled = true,
                ProfileId = profile.Id,
            },
        };

        using var manager = new SandboxManager(store, secrets, providers: [], egressProxy: proxy);
        var spec = manager.BuildInstanceSpec(
            project,
            targetWorkspace: null,
            project.Sandbox,
            profile,
            SandboxProviderCapabilities.For(SandboxProviderKind.Docker),
            apiKey: null);

        Assert.True(proxy.IsRunning);
        var expectedUrl = proxy.GetProfileProxyUrl(profile.Id);
        Assert.Equal(expectedUrl, spec.Environment["HTTP_PROXY"]);
        Assert.Equal(expectedUrl, spec.Environment["HTTPS_PROXY"]);
        Assert.Contains($"{profile.Id}:", expectedUrl, StringComparison.Ordinal);
        Assert.Contains("host.docker.internal", spec.Environment["NO_PROXY"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task PerProfilePolicies_RequireAuth_AndIsolateAllowlistsConcurrently()
    {
        using var proxy = new SandboxEgressProxy();
        Assert.True(proxy.Start(bindAddress: IPAddress.Loopback, requireAuthentication: true));

        var urlA = new Uri(proxy.RegisterProfilePolicy("prof-a", ["github.com"]));
        var urlB = new Uri(proxy.RegisterProfilePolicy("prof-b", ["*.npmjs.org"]));

        // Unauthenticated or wrong-token requests must be rejected with 407 Proxy Authentication Required.
        Assert.StartsWith("HTTP/1.1 407", await SendConnectAsync(proxy.Port, "github.com:443"));
        Assert.StartsWith("HTTP/1.1 407", await SendConnectAsync(proxy.Port, "github.com:443", "prof-a:wrong-token"));

        // Profile A allows github.com but blocks registry.npmjs.org (403); Profile B blocks github.com (403) while still blocking LAN.
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "registry.npmjs.org:443", urlA.UserInfo));
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "github.com:443", urlB.UserInfo));
        Assert.StartsWith("HTTP/1.1 403", await SendConnectAsync(proxy.Port, "169.254.169.254:80", urlA.UserInfo));
    }

    private static async Task<string> SendConnectAsync(int port, string target, string? basicUserInfo = null)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = tcp.GetStream();
        var authLine = string.IsNullOrEmpty(basicUserInfo)
            ? ""
            : $"Proxy-Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes(basicUserInfo))}\r\n";
        var req = $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n{authLine}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
        await stream.FlushAsync();

        var buf = new byte[512];
        var read = await stream.ReadAsync(buf);
        return Encoding.ASCII.GetString(buf, 0, read);
    }
}
