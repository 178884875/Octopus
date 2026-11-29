using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using Octopus.Sandbox.DevContainer;
using Octopus.Sandbox.Providers.Docker;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class DevContainerImporterTests
{
    [Fact]
    public void ParseJson_HandlesJsoncCommentsPortsEnvAndPostCreate()
    {
        var jsonc = """
        {
            // Node dev container with trailing commas
            "name": "Octopus App",
            "image": "mcr.microsoft.com/devcontainers/javascript-node:22",
            "workspaceFolder": "/workspaces/app",
            "forwardPorts": [3000, "5173", 3000, -1],
            "containerEnv": {
                "NODE_ENV": "development",
                "HOST_SECRET": "${localEnv:SECRET_KEY}",
            },
            "postCreateCommand": ["npm", "ci"],
        }
        """;

        var spec = DevContainerImporter.ParseJson(jsonc);

        Assert.NotNull(spec);
        Assert.Equal("Octopus App", spec.Name);
        Assert.Equal("mcr.microsoft.com/devcontainers/javascript-node:22", spec.Image);
        Assert.Equal("/workspaces/app", spec.WorkspaceFolder);
        Assert.Equal([3000, 5173], spec.ForwardPorts);
        Assert.Equal("development", spec.ContainerEnv["NODE_ENV"]);
        Assert.False(spec.ContainerEnv.ContainsKey("HOST_SECRET"));
        Assert.Equal(["npm ci"], spec.PostCreateCommands);
    }

    [Fact]
    public void TryLoadFromDirectory_FindsNestedAndRootFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-dc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".devcontainer"));
        try
        {
            File.WriteAllText(
                Path.Combine(dir, ".devcontainer", "devcontainer.json"),
                """{"image":"ubuntu:24.04","forwardPorts":[8080],"postCreateCommand":"echo ready"}""");

            var spec = DevContainerImporter.TryLoadFromDirectory(dir);
            Assert.NotNull(spec);
            Assert.Equal("ubuntu:24.04", spec.Image);
            Assert.Equal([8080], spec.ForwardPorts);
            Assert.Equal(["echo ready"], spec.PostCreateCommands);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryLoadFromDirectory_ParsesBuildDockerfileArgsContextAndFeatures()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-dc-build-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".devcontainer"));
        try
        {
            File.WriteAllText(Path.Combine(dir, ".devcontainer", "Dockerfile"), "FROM alpine:3.20\n");
            File.WriteAllText(
                Path.Combine(dir, ".devcontainer", "devcontainer.json"),
                """
                {
                    "name": "Custom Build",
                    "build": {
                        "dockerfile": "Dockerfile",
                        "context": "..",
                        "args": {
                            "VARIANT": "22",
                            "INSTALL_ZSH": true,
                            "HOST_TOKEN": "${localEnv:TOKEN}"
                        }
                    },
                    "features": {
                        "ghcr.io/devcontainers/features/node:1": {}
                    }
                }
                """);

            var spec = DevContainerImporter.TryLoadFromDirectory(dir);
            Assert.NotNull(spec);
            Assert.True(spec.HasDockerfile);
            Assert.Equal(Path.GetFullPath(Path.Combine(dir, ".devcontainer", "Dockerfile")), spec.DockerfilePath);
            Assert.Equal(Path.GetFullPath(dir), spec.BuildContextPath);
            Assert.Equal(".devcontainer/Dockerfile", DevContainerImporter.GetDockerfileRelativeToContext(spec));
            Assert.NotNull(spec.BuildArgs);
            Assert.Equal("22", spec.BuildArgs["VARIANT"]);
            Assert.Equal("true", spec.BuildArgs["INSTALL_ZSH"]);
            Assert.False(spec.BuildArgs.ContainsKey("HOST_TOKEN"));
            Assert.NotNull(spec.Features);
            Assert.Contains("ghcr.io/devcontainers/features/node:1", spec.Features);

            var tag = DevContainerImporter.BuildDeterministicImageTag("proj-1", spec);
            Assert.StartsWith("octopus-dc-", tag);
            Assert.EndsWith(":latest", tag);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DockerEngineClient_BuildImageAsync_PacksContextTarSkippingGitAndNodeModules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-dc-tar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".devcontainer"));
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        Directory.CreateDirectory(Path.Combine(dir, "node_modules", "pkg"));
        try
        {
            File.WriteAllText(Path.Combine(dir, ".devcontainer", "Dockerfile"), "FROM alpine:3.20\n");
            File.WriteAllText(Path.Combine(dir, "README.md"), "hello");
            File.WriteAllText(Path.Combine(dir, ".git", "HEAD"), "ref: refs/heads/main");
            File.WriteAllText(Path.Combine(dir, "node_modules", "pkg", "index.js"), "module.exports = 1;");

            string? capturedUrl = null;
            var entries = new List<string>();
            var handler = new BuildCaptureHandler(async req =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
                await using var body = await req.Content!.ReadAsStreamAsync();
                await using var gzip = new GZipStream(body, CompressionMode.Decompress);
                await using var tar = new TarReader(gzip);
                while (await tar.GetNextEntryAsync() is { } entry)
                {
                    entries.Add(entry.Name);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"stream\":\"Step 1/1 : FROM alpine:3.20\\n\"}\n{\"stream\":\"Successfully tagged octopus-dc-test:latest\\n\"}\n", Encoding.UTF8),
                };
            });

            var progress = new List<string>();
            using var client = new DockerEngineClient(handler);
            await client.BuildImageAsync(
                dir,
                ".devcontainer/Dockerfile",
                "octopus-dc-test:latest",
                new Dictionary<string, string> { ["NODE_VER"] = "22" },
                progress.Add,
                CancellationToken.None);

            Assert.NotNull(capturedUrl);
            Assert.Contains("/v1.43/build?", capturedUrl);
            Assert.Contains("t=octopus-dc-test%3Alatest", capturedUrl);
            Assert.Contains("dockerfile=.devcontainer%2FDockerfile", capturedUrl);
            Assert.Contains("buildargs=", capturedUrl);
            Assert.Contains(".devcontainer/Dockerfile", entries);
            Assert.Contains("README.md", entries);
            Assert.DoesNotContain(entries, e => e.StartsWith(".git/", StringComparison.Ordinal));
            Assert.DoesNotContain(entries, e => e.StartsWith("node_modules/", StringComparison.Ordinal));
            Assert.Contains(progress, p => p.Contains("Step 1/1", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class BuildCaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }
}
