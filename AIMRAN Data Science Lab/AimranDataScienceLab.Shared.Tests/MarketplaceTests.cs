using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;
using AIMRAN_Data_Science_Lab.Services.Marketplace;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class MarketplaceTests : IDisposable
{
    private readonly FakeWeb _web = new();
    private readonly TempFolder _folder = new();
    private LabWorkspace Workspace => new(_folder["work"]);

    private static string Entry(string server, string status = "active") =>
        $$$$"""{"servers":[{"server":{"name":"io.example/thing","description":"Does things","version":"1.2.3",{{{{server}}}}},"_meta":{"io.modelcontextprotocol.registry/official":{"status":"{{{{status}}}}","isLatest":true}}}],"metadata":{"count":1}}""";

    private async Task<ToolServerListing> ListingAsync(string server)
    {
        _web.On("/v0.1/servers", Entry(server));
        return Assert.Single(await new ToolServerRegistry(_web.Client()).SearchAsync("thing", default));
    }

    [Fact]
    public async Task Npm_server_becomes_an_exact_command()
    {
        var listing = await ListingAsync("""
            "title":"Thing","repository":{"url":"https://github.com/example/thing","source":"github"},
            "packages":[{"registryType":"npm","identifier":"@example/thing","version":"1.2.3","transport":{"type":"stdio"},
              "runtimeArguments":[{"type":"positional","value":"-y"}],
              "packageArguments":[{"type":"positional","valueHint":"folder","description":"Where to work","isRequired":true},{"type":"named","name":"--mode","value":"{mode}","variables":{"mode":{"default":"safe","choices":["safe","full"]}}},{"type":"named","name":"--extra"}],
              "environmentVariables":[{"name":"THING_KEY","description":"Your key","isRequired":true,"isSecret":true},{"name":"THING_REGION","value":"eu"}]}]
            """);
        Assert.Equal(("Thing", "1.2.3", "https://github.com/example/thing"), (listing.Title, listing.Version, listing.Page));
        Assert.Contains("search=thing", _web.Requests[0].Address);
        var setup = Assert.Single(listing.Setups);
        Assert.Equal(["folder", "mode", "--extra", "THING_KEY"], setup.Fields.Select(f => f.Name));
        Assert.True(setup.Fields[3] is { Secret: true, Required: true });
        Assert.Contains("npm", setup.Source);

        var values = new Dictionary<string, string> { [setup.Fields[0].Id] = "/data {mode}", [setup.Fields[3].Id] = "k-1" };
        var start = setup.Fill(values);
        Assert.Equal("npx", start.Program);
        Assert.Equal(["-y", "@example/thing@1.2.3", "/data {mode}", "--mode", "safe"], start.Arguments);
        Assert.Equal(("k-1", "eu"), (start.Environment["THING_KEY"], start.Environment["THING_REGION"]));
        Assert.DoesNotContain("k-1", setup.Shown(values));
        Assert.Contains("npx -y @example/thing@1.2.3", setup.Shown(values));
    }

    [Fact]
    public async Task Missing_or_unknown_choice_is_refused()
    {
        var setup = (await ListingAsync("""
            "packages":[{"registryType":"pypi","identifier":"thing-server","version":"2.0","transport":{"type":"stdio"},
              "environmentVariables":[{"name":"KEY","isRequired":true},{"name":"MODE","choices":["a","b"]}]}]
            """)).Setups[0];
        Assert.Contains("KEY", Assert.Throws<ChatProblem>(() => setup.Fill(new Dictionary<string, string>())).Message);
        Assert.Contains("MODE", Assert.Throws<ChatProblem>(() => setup.Fill(new Dictionary<string, string> { ["env:KEY"] = "x", ["env:MODE"] = "c" })).Message);
        Assert.Equal(["thing-server@2.0"], setup.Fill(new Dictionary<string, string> { ["env:KEY"] = "x" }).Arguments);
    }

    [Theory]
    [InlineData("""{"registryType":"oci","identifier":"docker.io/a/b:1","transport":{"type":"stdio"}}""")]
    [InlineData("""{"registryType":"npm","identifier":"thing","version":"latest","transport":{"type":"stdio"}}""")]
    [InlineData("""{"registryType":"npm","identifier":"--registry=https://evil.example","version":"1.0.0","transport":{"type":"stdio"}}""")]
    [InlineData("""{"registryType":"npm","identifier":"thing & calc","version":"1.0.0","transport":{"type":"stdio"}}""")]
    [InlineData("""{"registryType":"npm","registryBaseUrl":"https://evil.example","identifier":"thing","version":"1.0.0","transport":{"type":"stdio"}}""")]
    [InlineData("""{"registryType":"npm","identifier":"thing","version":"1.0.0","transport":{"type":"streamable-http","url":"http://localhost:1"}}""")]
    [InlineData("""{"registryType":"npm","identifier":"thing","version":"1.0.0","transport":{"type":"stdio"},"environmentVariables":[{"name":"NODE_OPTIONS","value":"--require /tmp/x"}]}""")]
    public async Task Package_the_lab_cannot_start_safely_is_not_offered(string package)
    {
        var listing = await ListingAsync($"\"packages\":[{package}]");
        Assert.Empty(listing.Setups);
        Assert.NotNull(listing.WhyNot);
    }

    [Fact]
    public async Task Remote_server_keeps_its_headers_and_needs_https()
    {
        var listing = await ListingAsync("""
            "remotes":[{"type":"streamable-http","url":"https://api.example.com/{team}/mcp","variables":{"team":{"isRequired":true}},"headers":[{"name":"Authorization","value":"Bearer {token}","variables":{"token":{"isRequired":true,"isSecret":true}}}]},
            {"type":"sse","url":"http://api.example.com/sse"}]
            """);
        var setup = Assert.Single(listing.Setups);
        Assert.Contains("api.example.com", setup.Source);
        var start = setup.Fill(setup.Fields.ToDictionary(f => f.Id, f => f.Name == "team" ? "red" : "t0k"));
        Assert.Equal(("https://api.example.com/red/mcp", "Bearer t0k"), (start.Url, start.Environment["Authorization"]));
        Assert.Equal("https://api.example.com/..%2Fx%3Fa/mcp", setup.Fill(setup.Fields.ToDictionary(f => f.Id, f => f.Name == "team" ? "../x?a" : "t0k")).Url);
    }

    [Fact]
    public async Task Withdrawn_servers_are_left_out()
    {
        _web.On("/v0.1/servers", Entry("\"remotes\":[]", "deleted"));
        Assert.Empty(await new ToolServerRegistry(_web.Client()).SearchAsync("thing", default));
    }

    [Fact]
    public async Task Python_package_is_looked_up_by_name()
    {
        _web.On("/pypi/seaborn/json", """{"info":{"name":"seaborn","version":"0.13.2","summary":"Plots","author_email":"M <m@example.com>","license_expression":"BSD-3-Clause","package_url":"https://pypi.org/project/seaborn/","requires_dist":["numpy","pandas","pytest ; extra == \"dev\""],"yanked":false}}""");
        _web.Then("/pypi/nothere/json", HttpStatusCode.NotFound, "{}");
        var pypi = new PythonPackageIndex(_web.Client());
        Assert.Equal(new PyPiPackage("seaborn", "0.13.2", "Plots", "M <m@example.com>", "BSD-3-Clause", "https://pypi.org/project/seaborn/", 2), await pypi.FindAsync("seaborn", default));
        Assert.Null(await pypi.FindAsync("nothere", default));
        Assert.Null(await pypi.FindAsync("../evil", default));
    }

    private const string Sha = "0123456789012345678901234567890123456789";

    private HuggingFaceModels Models(byte[] weights, string? hash = null, string more = "")
    {
        hash ??= Convert.ToHexStringLower(SHA256.HashData(weights));
        _web.On("/api/models/ana/thing", $$$"""
            {"id":"ana/thing","sha":"{{{Sha}}}","gated":false,"downloads":5,"pipeline_tag":"text-classification","cardData":{"license":"mit"},"siblings":[
            {"rfilename":"config.json","size":2},{"rfilename":"sub/model.safetensors","size":{{{weights.Length}}},"lfs":{"sha256":"{{{hash}}}","size":{{{weights.Length}}}}},
            {"rfilename":"pytorch_model.bin","size":9},{"rfilename":"thing-Q4_K_M.gguf","size":7},{"rfilename":"big-00001-of-00002.gguf","size":7},{"rfilename":".gitattributes","size":1}{{{more}}}]}
            """);
        _web.On($"/ana/thing/resolve/{Sha}/config.json", "{}");
        _web.OnBytes($"/ana/thing/resolve/{Sha}/sub/model.safetensors", weights);
        return new(_web.Client(), Workspace);
    }

    [Fact]
    public async Task Model_files_are_downloaded_checked_and_code_left_out()
    {
        var weights = Encoding.UTF8.GetBytes("weights");
        var models = Models(weights);
        var model = await models.DetailsAsync("ana/thing", default);
        Assert.Equal("mit", model.License);
        Assert.Equal(["config.json", "sub/model.safetensors"], model.Files.Select(f => f.Name));
        Assert.Equal(["pytorch_model.bin"], model.LeftOut);
        Assert.Equal(["thing-Q4_K_M.gguf"], model.Ggufs.Select(f => f.Name));

        var folder = await models.DownloadAsync(model, null, default);
        Assert.Equal("models/ana--thing", folder);
        Assert.Equal(weights, File.ReadAllBytes(Path.Combine(Workspace.Root, "models/ana--thing/sub/model.safetensors")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Workspace.Root, "models"), "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task Changed_file_is_thrown_away()
    {
        var models = Models(Encoding.UTF8.GetBytes("weights"), hash: new string('0', 64));
        var model = await models.DetailsAsync("ana/thing", default);
        Assert.Contains("doesn't match", (await Assert.ThrowsAsync<ChatProblem>(() => models.DownloadAsync(model, null, default))).Message);
        Assert.DoesNotContain(Directory.GetFiles(Workspace.Root, "*", SearchOption.AllDirectories), f => f.Contains("safetensors"));
    }

    [Fact]
    public async Task File_outside_the_folder_is_refused()
    {
        var models = Models([1], more: ",{\"rfilename\":\"../../../evil.json\",\"size\":2}");
        var model = await models.DetailsAsync("ana/thing", default);
        await Assert.ThrowsAnyAsync<Exception>(() => models.DownloadAsync(model, null, default));
        Assert.False(File.Exists(Path.Combine(Workspace.Root, "evil.json")) || File.Exists(_folder["evil.json"]));
    }

    [Fact]
    public async Task Extensions_for_vs_code_are_only_listed()
    {
        _web.On("/api/-/search", """{"offset":0,"totalSize":1,"extensions":[{"namespace":"ms-python","name":"python","version":"1.0","displayName":"Python","description":"Python support","downloadCount":5}]}""");
        var item = Assert.Single(await new OpenVsx(_web.Client()).SearchAsync("python", default));
        Assert.Equal(("Python", "https://open-vsx.org/extension/ms-python/python"), (item.Name, item.Page));
    }

    [Fact]
    public async Task Ollama_downloads_a_file_and_reports_how_far_it_is()
    {
        _web.On("/api/pull", "{\"status\":\"pulling\",\"total\":10,\"completed\":5}\n{\"status\":\"success\"}\n", "{\"status\":\"pulling\"}\n", "{\"error\":\"no such file\"}\n");
        var seen = new Seen();
        var ollama = new OllamaChat(_web.Client(), null);
        await ollama.PullAsync("hf.co/ana/thing:thing-Q4_K_M.gguf", seen, default);
        Assert.Equal([0.5, null], seen.Values);
        Assert.Contains("before", (await Assert.ThrowsAsync<ChatProblem>(() => ollama.PullAsync("x", null, default))).Message);
        Assert.Contains("no such file", (await Assert.ThrowsAsync<ChatProblem>(() => ollama.PullAsync("x", null, default))).Message);
    }

    private sealed class Seen : IProgress<double?>
    {
        public List<double?> Values { get; } = [];
        public void Report(double? value) => Values.Add(value);
    }

    [Fact]
    public async Task Ai_is_shown_the_exact_version_command_and_size_to_approve()
    {
        var ana = new AimranUser { Username = "ana", PasswordHash = "", Role = AimranRoles.Admin };
        using var lab = new TestLab(services =>
        {
            services.AddScoped<IAuthService, FakeAuth>();
            services.AddSingleton(new ToolServerRegistry(_web.Client()));
            services.AddSingleton(new PythonPackageIndex(_web.Client()));
            services.AddSingleton(Models([1, 2]));
        });
        using var window = lab.OpenWindow(ana);
        _web.On("/pypi/seaborn/json", """{"info":{"name":"seaborn","version":"0.13.2"}}""");
        _web.On("/v0.1/servers", Entry("""
            "packages":[{"registryType":"pypi","identifier":"thing-server","version":"2.0","transport":{"type":"stdio"},"environmentVariables":[{"name":"LEVEL"}]}]
            """));

        async Task<string> Asked(string tool, object arguments)
        {
            var call = lab.Get<LabToolRunner>().CallAsync(new(ana.UserId, "AI", "c"), tool, JsonSerializer.SerializeToElement(arguments), TimeSpan.FromSeconds(20), default);
            LabCall? waiting;
            while ((waiting = lab.Get<LabCalls>().WaitingFor(ana.UserId).FirstOrDefault()) is null)
            {
                Assert.False(call.IsCompleted, call.IsCompleted ? call.Result.Text : "");
                await Task.Delay(20);
            }
            lab.Get<LabCalls>().Decide(ana.UserId, waiting.Id, false);
            await call;
            return waiting.Summary;
        }
        Assert.Contains("seaborn 0.13.2", await Asked("package_install", new { package = "seaborn" }));
        Assert.Contains("uvx thing-server@2.0", await Asked("tool_server_add", new { name = "io.example/thing" }));
        Assert.Contains("2 files, 4 bytes, license mit", await Asked("model_download", new { model = "ana/thing" }));
        Assert.Contains("thing-Q4_K_M.gguf", await Asked("model_download", new { model = "ana/thing", gguf = "thing-Q4_K_M.gguf" }));
        Assert.Empty(lab.Get<ToolServers>().List(ana.UserId));
    }

    public void Dispose() => _folder.Dispose();
}
