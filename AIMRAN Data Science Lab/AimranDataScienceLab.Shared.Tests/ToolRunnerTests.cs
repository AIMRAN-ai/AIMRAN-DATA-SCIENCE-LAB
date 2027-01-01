using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class ToolRunnerTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    private readonly TestLab _lab;
    private readonly TestClock _clock = new();
    private readonly List<string> _ran = [];
    private readonly IServiceScope _window;
    private readonly AimranUser _ana = new() { Username = "ana", PasswordHash = "", Role = AimranRoles.DataScientist };
    private readonly LabCaller _caller;
    private string _target = "first";

    public ToolRunnerTests()
    {
        _lab = new TestLab(services =>
        {
            services.AddScoped<IAuthService, FakeAuth>();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(Tool("look", ToolRisk.Free));
            services.AddSingleton(Tool("train", ToolRisk.Ask));
            services.AddSingleton(Tool("erase", ToolRisk.Blocked));
            services.AddSingleton(new LabTool("break", "Break", "Always fails.", [], AimranPermission.ViewDatasets, ToolRisk.Free,
                (_, _) => Task.FromResult(new LabAction("Break", (_, _) => throw new InvalidOperationException("The file has no rows.")))));
        });
        _window = _lab.OpenWindow(_ana);
        _caller = new LabCaller(_ana.UserId, "Codex", "codex-1");
    }

    private LabToolRunner Runner => _lab.Get<LabToolRunner>();
    private LabCalls Calls => _lab.Get<LabCalls>();
    private FakeAuth Auth => (FakeAuth)_window.ServiceProvider.GetRequiredService<IAuthService>();
    private LabCall Waiting => Assert.Single(Calls.WaitingFor(_ana.UserId));

    private LabTool Tool(string name, ToolRisk risk) => new(name, name, "For tests.",
        [new("n", ToolType.Integer, "How many.", Required: true, Min: 1, Max: 5), new("mode", ToolType.Text, "How.", Choices: ["fast", "slow"])],
        AimranPermission.TrainModel, risk, (context, _) =>
        {
            var target = _target;
            return Task.FromResult(new LabAction($"{name} {target}", (_, _) =>
            {
                lock (_ran) _ran.Add($"{name} {target} {context.Arguments.Whole("n")}");
                return Task.FromResult(new LabToolResult("done"));
            }));
        });

    private Task<LabToolResult> Call(string tool, string arguments = "{\"n\":1}", TimeSpan? patience = null, LabCaller? caller = null) =>
        Runner.CallAsync(caller ?? _caller, tool, JsonDocument.Parse(arguments).RootElement, patience ?? Soon, default);

    private Task<LabToolResult> Status(string id) => Calls.StatusAsync(_caller, id, Long, default);

    [Fact]
    public async Task Free_call_runs_at_once()
    {
        Assert.Equal("done", (await Call("look", patience: Long)).Text);
        Assert.Equal(["look first 1"], _ran);
    }

    [Fact]
    public async Task Ask_does_not_run_until_approved()
    {
        var call = Call("train", patience: Long);
        Assert.Equal("train first", Waiting.Summary);
        Assert.Empty(_ran);
        Assert.True(Calls.Decide(_ana.UserId, Waiting.Id, approve: true));
        Assert.Equal("done", (await call).Text);
        Assert.Equal(["train first 1"], _ran);
    }

    [Fact]
    public async Task Open_pages_hear_of_a_change_but_not_of_reading_or_asking()
    {
        var heard = 0;
        _lab.Get<LabChanges>().Happened += () => heard++;
        await Call("look", patience: Long);
        await Call("train");
        Assert.Equal(0, heard);
        var id = Waiting.Id;
        Calls.Decide(_ana.UserId, id, approve: true);
        await Status(id);
        Assert.Equal(1, heard);
    }

    [Fact]
    public async Task Approval_covers_what_the_person_saw()
    {
        await Call("train");
        _target = "second";
        var id = Waiting.Id;
        Calls.Decide(_ana.UserId, id, approve: true);
        await Status(id);
        Assert.Equal(["train first 1"], _ran);
    }

    [Fact]
    public async Task Denied_call_never_runs()
    {
        var call = Call("train", patience: Long);
        var id = Waiting.Id;
        Calls.Decide(_ana.UserId, id, approve: false);
        var result = await call;
        Assert.True(result.IsError);
        Assert.Contains("denied", result.Text);
        Assert.False(Calls.Decide(_ana.UserId, id, approve: true));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Approval_runs_exactly_once()
    {
        await Call("train");
        var id = Waiting.Id;
        var approved = 0;
        Parallel.For(0, 20, _ => { if (Calls.Decide(_ana.UserId, id, approve: true)) Interlocked.Increment(ref approved); });
        await Status(id);
        Assert.Equal(1, approved);
        Assert.Single(_ran);
    }

    [Fact]
    public async Task Late_approval_still_runs_and_result_can_be_fetched()
    {
        var first = await Call("train");
        var id = Waiting.Id;
        Assert.False(first.IsError);
        Assert.Contains("approv", first.Text);
        Assert.Contains(id, first.Text);
        Calls.Decide(_ana.UserId, id, approve: true);
        Assert.Equal("done", (await Status(id)).Text);
        Assert.True((await Calls.StatusAsync(_caller with { Channel = "other" }, id, Soon, default)).IsError);
    }

    [Fact]
    public async Task Another_person_cannot_approve()
    {
        await Call("train");
        var other = Guid.NewGuid();
        Assert.Empty(Calls.WaitingFor(other));
        Assert.False(Calls.Decide(other, Waiting.Id, approve: true));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Expired_call_never_runs()
    {
        await Call("train");
        var id = Waiting.Id;
        _clock.Now += TimeSpan.FromMinutes(11);
        Assert.False(Calls.Decide(_ana.UserId, id, approve: true));
        Assert.Empty(Calls.WaitingFor(_ana.UserId));
        Assert.Contains("ten minutes", (await Status(id)).Text);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Role_change_while_waiting_stops_the_call()
    {
        await Call("train");
        var id = Waiting.Id;
        Auth.User = _ana with { Role = AimranRoles.Analyst };
        Calls.Decide(_ana.UserId, id, approve: true);
        Assert.True((await Status(id)).IsError);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Signing_out_cancels_what_was_waiting()
    {
        await Call("train");
        var id = Waiting.Id;
        await Auth.LogoutAsync();
        Auth.SignIn(_ana);
        Assert.False(Calls.Decide(_ana.UserId, id, approve: true));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Closing_the_last_window_cancels_what_was_waiting()
    {
        using var second = _lab.OpenWindow(_ana);
        await Call("train");
        _window.Dispose();
        Assert.Single(Calls.WaitingFor(_ana.UserId));
        second.Dispose();
        Assert.Empty(Calls.WaitingFor(_ana.UserId));
    }

    [Fact]
    public async Task Signed_out_owner_is_refused()
    {
        await Auth.LogoutAsync();
        var result = await Call("look");
        Assert.True(result.IsError);
        Assert.Contains("sign in", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_ran);
    }

    [Theory]
    [InlineData("break", AimranRoles.Viewer)]
    [InlineData("look", AimranRoles.Analyst)]
    public async Task Viewer_and_missing_permission_are_refused(string tool, string role)
    {
        Auth.User = _ana with { Role = role };
        var result = await Call(tool, tool == "break" ? "{}" : "{\"n\":1}");
        Assert.True(result.IsError);
        Assert.Contains(role, result.Text);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Blocked_tool_never_runs()
    {
        Assert.True((await Call("erase")).IsError);
        Assert.Empty(Calls.WaitingFor(_ana.UserId));
        Assert.DoesNotContain(_lab.Get<LabToolCatalog>().Offered, t => t.Name == "erase");
        Assert.Empty(_ran);
    }

    [Theory]
    [InlineData("{}", "n")]
    [InlineData("{\"n\":\"one\"}", "n")]
    [InlineData("{\"n\":1.5}", "n")]
    [InlineData("{\"n\":9}", "5")]
    [InlineData("{\"n\":1,\"mode\":\"odd\"}", "fast, slow")]
    [InlineData("{\"n\":1,\"colour\":\"red\"}", "colour")]
    [InlineData("[1]", "object")]
    public async Task Unknown_and_wrong_arguments_are_named(string arguments, string named)
    {
        var result = await Call("look", arguments);
        Assert.True(result.IsError);
        Assert.Contains(named, result.Text);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Tool_error_text_is_returned()
    {
        var result = await Call("break", "{}", Long);
        Assert.True(result.IsError);
        Assert.Equal("The file has no rows.", result.Text);
        Assert.Contains("no tool", (await Call("missing")).Text);
    }

    [Fact]
    public async Task Same_call_twice_asks_once()
    {
        await Call("train", "{\"n\":1,\"mode\":\"fast\"}");
        await Call("train", "{ \"mode\":\"fast\", \"n\":1 }");
        Assert.Single(Calls.WaitingFor(_ana.UserId));
        await Call("train", "{\"n\":2,\"mode\":\"fast\"}");
        await Call("train", "{\"n\":1,\"mode\":\"fast\"}", caller: _caller with { Channel = "other" });
        Assert.Equal(3, Calls.WaitingFor(_ana.UserId).Count);
    }

    [Fact]
    public async Task One_tool_cannot_flood_the_person_with_questions()
    {
        for (var n = 1; n <= 5; n++) await Call("train", $"{{\"n\":{n}}}");
        var result = await Call("train", "{\"n\":1,\"mode\":\"slow\"}");
        Assert.True(result.IsError);
        Assert.Equal(5, Calls.WaitingFor(_ana.UserId).Count);
    }

    public void Dispose()
    {
        _window.Dispose();
        _lab.Dispose();
    }
}
