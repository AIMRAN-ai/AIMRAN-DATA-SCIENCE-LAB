using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Agent.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class ConnectTests : IDisposable
{
    private const string Address = "http://127.0.0.1:8901/mcp";
    private readonly TestLab _lab = new(services => services.AddScoped<IAuthService, FakeAuth>());
    private readonly AimranUser _ana = new() { Username = "ana", PasswordHash = "", Role = AimranRoles.Admin };

    [Fact]
    public void Every_tool_has_a_setup_with_the_address_and_secret()
    {
        Assert.Equal(["Codex", "OpenCode", "Claude Code", "Cursor", "VS Code", "Another tool"], ConnectGuide.Apps);
        foreach (var app in ConnectGuide.Apps)
        {
            var setup = ConnectGuide.For(app, Address, "s3cret");
            Assert.Contains(Address, setup.Copy);
            Assert.Contains("s3cret", setup.Copy);
            Assert.NotEmpty(setup.Where);
            Assert.NotEmpty(setup.Then);
        }
    }

    [Theory]
    [InlineData("OpenCode", "mcp")]
    [InlineData("Cursor", "mcpServers")]
    [InlineData("VS Code", "servers")]
    public void Settings_files_are_valid_json(string app, string section)
    {
        var server = JsonDocument.Parse(ConnectGuide.For(app, Address, "s3cret").Copy).RootElement.GetProperty(section).GetProperty("aimran-lab");
        Assert.Equal(Address, server.GetProperty("url").GetString());
        Assert.Equal("Bearer s3cret", server.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Fact]
    public async Task Test_makes_a_real_round_trip_and_leaves_no_secret_behind()
    {
        using var window = _lab.OpenWindow(_ana);
        var server = _lab.Get<LabMcpServer>();
        await server.StartAsync(FreePort());
        var answer = await _lab.Get<LabConnectionTest>().RunAsync(_ana.UserId);
        await server.StopAsync();
        Assert.True(answer.Works, answer.Text);
        Assert.Contains($"{_lab.Get<LabToolCatalog>().Offered.Count()} tools", answer.Text);
        Assert.False(_lab.Get<LabConnections>().Any());
    }

    [Fact]
    public async Task Test_says_when_nothing_is_listening()
    {
        var answer = await _lab.Get<LabConnectionTest>().RunAsync(_ana.UserId);
        Assert.False(answer.Works);
        Assert.Contains("isn't running", answer.Text);
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public void Dispose() => _lab.Dispose();
}
