using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AimranDataScienceLab.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class ToolsTests : IDisposable
{
    private const string Png = "iVBORw0KGgo=";
    private readonly TestLab _lab;
    private readonly IServiceScope _window;
    private readonly LabCaller _caller;
    private readonly AimranUser _ana = new() { Username = "ana", PasswordHash = "", Role = AimranRoles.Admin };

    public ToolsTests()
    {
        _lab = new TestLab(services => services.AddScoped<IAuthService, FakeAuth>());
        _window = _lab.OpenWindow(_ana);
        _caller = new LabCaller(_ana.UserId, "Codex", "codex-1");
    }

    private LabCalls Calls => _lab.Get<LabCalls>();
    private string LastId => _lab.Get<ActivityLog>().Recent(_ana.UserId, 1)[0].Id;

    /// <summary>Calls a tool, as AI would. With an answer, it must first wait for the person.</summary>
    private async Task<LabToolResult> Call(string tool, object arguments, bool? approve = null)
    {
        var call = _lab.Get<LabToolRunner>().CallAsync(_caller, tool, JsonSerializer.SerializeToElement(arguments), TimeSpan.FromSeconds(20), default);
        if (approve is null) return await call;
        while (Calls.WaitingFor(_ana.UserId).Count == 0)
        {
            if (call.IsCompleted) Assert.Fail("It didn't ask: " + (await call).Text);
            await Task.Delay(5);
        }
        Calls.Decide(_ana.UserId, Calls.WaitingFor(_ana.UserId)[0].Id, approve.Value);
        return await call;
    }

    private async Task<string> Ok(string tool, object arguments, bool? approve = null)
    {
        var result = await Call(tool, arguments, approve);
        Assert.False(result.IsError, result.Text);
        return result.Text;
    }

    private async Task<string> Refused(string tool, object arguments, bool? approve = null)
    {
        var result = await Call(tool, arguments, approve);
        Assert.True(result.IsError, result.Text);
        return result.Text;
    }

    private async Task<MlModel> Model(string name, string dataset = "visits", double accuracy = 0.9)
    {
        var data = (await _lab.Datasets.GetAllAsync()).FirstOrDefault(d => d.Name == dataset) ?? await _lab.ImportAsync(dataset, "age,bought\n20,no\n50,yes\n");
        var project = (await _lab.Get<IProjectService>().GetAllAsync()).FirstOrDefault() ?? await _lab.Get<IProjectService>().CreateAsync("Shop", _lab.Workspace.Root);
        var experiment = await _lab.Get<IExperimentService>().CreateAsync("Try " + name, project.Id, data.Id);
        return await _lab.Get<IModelService>().RegisterAsync(new MlModel
        {
            Name = name, ExperimentId = experiment.Id, Algorithm = "random_forest", Framework = "scikit-learn", Status = ModelStatus.Trained,
            FilePath = new string('a', 32) + ".skops", PerformanceMetrics = new Dictionary<string, double> { ["accuracy"] = accuracy }
        });
    }

    [Fact]
    public void Risk_table_matches_the_plan()
    {
        var tools = LabTools.All.ToLookup(t => t.Risk, t => t.Name);
        string Names(ToolRisk risk) => string.Join(" ", tools[risk].Order(StringComparer.Ordinal));
        Assert.Equal("call_status dataset_list dataset_outliers dataset_preview dataset_profile experiment_list file_list file_read file_search lab_status " +
            "marketplace_search model_compare model_evaluate model_list model_predict package_list project_list", Names(ToolRisk.Free));
        Assert.Equal("chart_create dataset_clean dataset_import experiment_create file_write project_create undo", Names(ToolRisk.Undoable));
        Assert.Equal("code_run dataset_delete experiment_delete file_delete model_download model_promote model_train package_install package_uninstall runtime_control tool_server_add", Names(ToolRisk.Ask));
        Assert.Equal("model_delete", Names(ToolRisk.Blocked));
    }

    [Fact]
    public void Every_tool_has_a_valid_schema_and_a_description()
    {
        foreach (var tool in LabTools.All)
        {
            Assert.Matches("^[a-z]+(_[a-z]+)*$", tool.Name);
            Assert.InRange(tool.Description.Length, 15, 600);
            var schema = tool.Schema();
            Assert.Equal("object", schema["type"]!.GetValue<string>());
            foreach (var parameter in tool.Parameters) Assert.InRange(parameter.Description.Length, 5, 600);
            Assert.All(schema["properties"]!.AsObject(), p => Assert.NotNull(p.Value!["type"]));
        }
    }

    [Fact]
    public async Task Status_and_lists_describe_the_lab()
    {
        await Model("Buyers");
        Assert.Contains(_lab.Workspace.Root, JsonDocument.Parse(await Ok("lab_status", new { })).RootElement.GetProperty("folder").GetString());
        Assert.Contains("visits", await Ok("dataset_list", new { }));
        Assert.Contains("Shop", await Ok("project_list", new { }));
        Assert.Contains("Try Buyers", await Ok("experiment_list", new { project = "shop" }));
        Assert.Contains("Buyers", await Ok("model_list", new { }));
    }

    [Fact]
    public async Task Preview_and_profile_read_the_data()
    {
        await _lab.ImportAsync("visits", "age,city\n20,Pune\n,Goa\n41,Pune\n");
        var preview = await Ok("dataset_preview", new { dataset = "visits", rows = 2 });
        Assert.Contains("Goa", preview);
        Assert.DoesNotContain("41", preview);
        var profile = JsonDocument.Parse(await Ok("dataset_profile", new { dataset = "visits" })).RootElement;
        Assert.Equal(1, profile.GetProperty("columns")[0].GetProperty("missing").GetInt32());
    }

    [Fact]
    public async Task Datasets_can_be_named_or_given_by_id()
    {
        var first = await _lab.ImportAsync("visits", "a,b\n1,2\n");
        await _lab.Datasets.CreateVersionAsync(first.Id, _lab.Folder.Write("work/datasets/next.csv", "a,b\n7,8\n"));
        Assert.Contains("7", await Ok("dataset_preview", new { dataset = "Visits" }));
        Assert.Contains("1", await Ok("dataset_preview", new { dataset = "visits v1" }));
        Assert.Contains("1", await Ok("dataset_preview", new { dataset = first.Id.ToString() }));
        Assert.Contains("visits", await Refused("dataset_preview", new { dataset = "visit" }));
    }

    [Fact]
    public async Task Ambiguous_names_list_the_choices()
    {
        var one = await _lab.ImportAsync("visits", "a,b\n1,2\n");
        var two = await _lab.ImportAsync("visits", "a,b\n3,4\n");
        var error = await Refused("dataset_preview", new { dataset = "visits" });
        Assert.Contains(one.Id.ToString(), error);
        Assert.Contains(two.Id.ToString(), error);
    }

    [Fact]
    public async Task Import_inside_the_folder_is_undoable_and_outside_asks()
    {
        _lab.Folder.Write("work/raw/orders.csv", "a,b\n1,2\n");
        await Ok("dataset_import", new { path = "raw/orders.csv", name = "Orders" });
        await Ok("undo", new { call_id = LastId });
        Assert.Empty(await _lab.Datasets.GetAllAsync());
        Assert.True(File.Exists(_lab.Folder["work/raw/orders.csv"]));

        var outside = _lab.Folder.Write("private.csv", "a,b\n1,2\n");
        await Refused("dataset_import", new { path = outside }, approve: false);
        Assert.Empty(await _lab.Datasets.GetAllAsync());
        await Ok("dataset_import", new { path = outside }, approve: true);
        var copy = Assert.Single(await _lab.Datasets.GetAllAsync()).FilePath;
        await Ok("undo", new { call_id = LastId });
        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task A_missing_file_is_answered_with_where_to_look()
    {
        // OpenCode's AI looked in its own working folder, and gave up when it only heard that the file wasn't there.
        _lab.Folder.Write("work/orders.csv", "a,b\n1,2\n");
        Assert.EndsWith("The lab's folder has one with that name: use the path orders.csv.", await Refused("dataset_import", new { path = _lab.Folder["elsewhere/orders.csv"] }));
        Assert.EndsWith($"Paths start in the lab's folder, {_lab.Workspace.Root}. Use file_list to see the files.", await Refused("dataset_import", new { path = "sales.csv" }));
    }

    [Theory]
    [InlineData(@"\\server\share\a.csv")]
    [InlineData("//server/share/a.csv")]
    [InlineData(@"\\?\C:\a.csv")]
    public async Task Network_paths_are_refused_before_anything_looks_at_them(string path) =>
        Assert.Contains("Copy the file", await Refused("dataset_import", new { path }));

    [Fact]
    public async Task Clean_saves_a_version_that_undo_removes()
    {
        await _lab.ImportAsync("visits", "a,b\n1,2\n1,2\n");
        _lab.Engine.On("/api/cleaning/apply", body =>
        {
            File.WriteAllText(body.GetProperty("output_path").GetString()!, "a,b\n1,2\n");
            return new { changed = true, rows_before = 2, rows_after = 1, columns_before = 2, columns_after = 2, steps = Array.Empty<object>() };
        });
        var text = await Ok("dataset_clean", new { dataset = "visits", steps = new[] { new { operation = "remove_duplicates", options = new { keep = "last" } } } });
        Assert.Contains("visits v2", text);
        Assert.Equal("last", _lab.Engine.Requests[^1].Body.GetProperty("steps")[0].GetProperty("options").GetProperty("keep").GetString());
        await Ok("undo", new { call_id = LastId });
        Assert.Single(await _lab.Datasets.GetAllAsync());
        Assert.Single(Directory.GetFiles(_lab.Folder["work/datasets"]));
        Assert.Contains("remove_duplicates", await Refused("dataset_clean", new { dataset = "visits", steps = new[] { new { operation = "polish" } } }));
    }

    [Fact]
    public async Task Chart_returns_a_picture_and_keeps_the_file()
    {
        await _lab.ImportAsync("visits", "city,n\nPune,2\n");
        _lab.Engine.On("/api/visualization/generate", _ => new { chart_type = "bar", figure_base64 = Png, python_code = "plt", summary = "Sum of n by city: Pune 3." });
        var result = await Call("chart_create", new { dataset = "visits", type = "bar", x = "city", y = "n", aggregate = "sum" });
        Assert.Equal(Convert.FromBase64String(Png), result.Image);
        Assert.Contains(".png.\nSum of n by city: Pune 3.\n", result.Text);
        Assert.Equal("sum", _lab.Engine.Requests[^1].Body.GetProperty("options").GetProperty("aggregate").GetString());
        Assert.Single(Directory.GetFiles(_lab.Folder["work/charts"], "*.png"));
        await Ok("undo", new { call_id = LastId });
        Assert.Empty(Directory.GetFiles(_lab.Folder["work/charts"]));
    }

    [Fact]
    public async Task Projects_and_experiments_can_be_created_and_undone()
    {
        await _lab.ImportAsync("visits", "a,b\n1,2\n");
        await Ok("project_create", new { name = "Shop" });
        var project = LastId;
        await Ok("experiment_create", new { name = "First", dataset = "visits" });
        await Refused("undo", new { call_id = project });
        await Ok("undo", new { call_id = LastIdOf("experiment_create") });
        await Ok("undo", new { call_id = project });
        Assert.Empty(await _lab.Get<IProjectService>().GetAllAsync());
    }

    private string LastIdOf(string tool) => _lab.Get<ActivityLog>().Recent(_ana.UserId, 50).First(a => a.Tool == tool).Id;

    [Fact]
    public async Task Training_asks_and_reports_the_scores()
    {
        await _lab.ImportAsync("visits", "age,bought\n20,no\n50,yes\n");
        _lab.Engine.On("/api/models/train", _ => new
        {
            model_path = new string('b', 32) + ".skops", metrics = new { accuracy = 0.75 }, training_duration_seconds = 1.0, task = "classification",
            target_column = "bought", feature_columns = new[] { "age" }, train_sample_count = 8, test_sample_count = 2, size_bytes = 10
        });
        await Refused("model_train", new { dataset = "visits", target = "bought", algorithm = "random_forest" }, approve: false);
        Assert.Empty(_lab.Engine.Requests);
        var text = await Ok("model_train", new { dataset = "visits", target = "bought", algorithm = "random_forest", settings = new { max_depth = 3 } }, approve: true);
        Assert.Contains("0.75", text);
        Assert.Equal(3, _lab.Engine.Requests[^1].Body.GetProperty("hyperparameters").GetProperty("max_depth").GetInt32());
        Assert.Single(await _lab.Get<IModelService>().GetAllAsync());
        Assert.Contains("max_depth", await Refused("model_train", new { dataset = "visits", target = "bought", algorithm = "decision_tree", settings = new { depth = 3 } }));
        Assert.Contains("Leave settings out", await Refused("model_train", new { dataset = "visits", target = "bought", algorithm = "linear_regression", settings = new { alpha = 0.1 } }));
    }

    [Fact]
    public async Task Models_can_be_compared_tested_and_used()
    {
        await Model("Weak", accuracy: 0.6);
        await Model("Strong", accuracy: 0.9);
        var compared = await Ok("model_compare", new { models = new[] { "Weak", "Strong" }, metric = "accuracy" });
        Assert.True(compared.IndexOf("Strong", StringComparison.Ordinal) < compared.IndexOf("Weak", StringComparison.Ordinal));
        _lab.Engine.On("/api/models/evaluate", _ => new { metrics = new { accuracy = 0.5 }, test_sample_count = 2 })
            .On("/api/models/predict", _ => new { predictions = new[] { "yes" }, probabilities = new[] { 0.8 } });
        var evaluated = await Ok("model_evaluate", new { model = "Weak", dataset = "visits" });
        // A small model quoted whatever was called "scores", so the names say which ones count.
        Assert.Matches("""too good.*"scores_on_unseen_rows":\{"accuracy":0\.6\}.*"scores_on_this_data":\{"accuracy":0\.5\}""", evaluated);
        Assert.Contains("yes", await Ok("model_predict", new { model = "Strong", rows = new[] { new { age = 50 } } }));
        Assert.Equal(50, _lab.Engine.Requests[^1].Body.GetProperty("input_data")[0].GetProperty("age").GetInt32());
    }

    [Fact]
    public async Task Promoting_asks_and_deleting_a_model_is_refused()
    {
        var model = await Model("Buyers");
        await Ok("model_promote", new { model = "Buyers", stage = "validated" }, approve: true);
        Assert.Equal(ModelStatus.Validated, (await _lab.Get<IModelService>().GetByIdAsync(model.Id))!.Status);
        await Refused("model_delete", new { model = "Buyers" });
        Assert.NotNull(await _lab.Get<IModelService>().GetByIdAsync(model.Id));
    }

    [Fact]
    public async Task Deleting_never_takes_trained_models_along()
    {
        await Model("Buyers");
        Assert.Contains("Buyers", await Refused("dataset_delete", new { dataset = "visits" }));
        Assert.Contains("Buyers", await Refused("experiment_delete", new { experiment = "Try Buyers" }));

        await _lab.ImportAsync("spare", "a,b\n1,2\n");
        var waiting = Call("dataset_delete", new { dataset = "spare" }, approve: null);
        while (Calls.WaitingFor(_ana.UserId).Count == 0) await Task.Delay(5);
        await Model("Late", "spare");
        Calls.Decide(_ana.UserId, Calls.WaitingFor(_ana.UserId)[0].Id, approve: true);
        Assert.Contains("Late", (await waiting).Text);

        await _lab.ImportAsync("unused", "a,b\n1,2\n");
        await Ok("dataset_delete", new { dataset = "unused" }, approve: true);
        Assert.DoesNotContain(await _lab.Datasets.GetAllAsync(), d => d.Name == "unused");
        Assert.True(File.Exists(_lab.Folder["work/datasets/unused.csv"]));
    }

    [Fact]
    public async Task Files_are_read_searched_written_and_deleted_inside_the_folder()
    {
        _lab.Folder.Write("work/notes/plan.md", "one\ntwo\nthree\n");
        Assert.Contains("notes/plan.md", await Ok("file_list", new { }));
        var read = await Ok("file_read", new { path = "notes/plan.md", from_line = 2, lines = 1 });
        Assert.Contains("two", read);
        Assert.DoesNotContain("three", read);
        Assert.Contains("notes/plan.md:3", await Ok("file_search", new { text = "THREE" }));

        await Ok("file_write", new { path = "notes/plan.md", content = "new" });
        Assert.Equal("new", File.ReadAllText(_lab.Folder["work/notes/plan.md"]));
        await Ok("undo", new { call_id = LastId });
        Assert.StartsWith("one", File.ReadAllText(_lab.Folder["work/notes/plan.md"]));

        await Ok("file_delete", new { path = "notes/plan.md" }, approve: true);
        Assert.False(File.Exists(_lab.Folder["work/notes/plan.md"]));
        await Ok("undo", new { call_id = LastId });
        Assert.True(File.Exists(_lab.Folder["work/notes/plan.md"]));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData(".env")]
    [InlineData("notes/.git/config")]
    public async Task Files_that_are_outside_or_protected_are_refused(string path)
    {
        _lab.Folder.Write("outside.txt", "secret");
        _lab.Folder.Write("work/.env", "KEY=secret");
        await Refused("file_read", new { path });
        await Refused("file_write", new { path, content = "x" });
        await Refused("file_delete", new { path });
        Assert.Equal("secret", File.ReadAllText(_lab.Folder["outside.txt"]));
        Assert.DoesNotContain(".env", await Ok("file_list", new { }));
        Assert.DoesNotContain("KEY", await Ok("file_search", new { text = "secret" }));
    }

    [Fact]
    public async Task Binary_files_are_not_read_as_text()
    {
        _lab.Folder.Write("work/picture.png", new byte[] { 1, 0, 2 });
        Assert.Contains("text", await Refused("file_read", new { path = "picture.png" }));
    }

    [Fact]
    public async Task Packages_ask_and_only_plain_names_are_allowed()
    {
        _lab.Engine.On("/api/code/packages", _ => new { packages = new[] { new { name = "pandas", version = "2" } } })
            .On("/api/code/packages/install", _ => new { success = false, package_name = "x", message = "No matching distribution" });
        Assert.Contains("pandas", await Ok("package_list", new { }));
        Assert.Contains("No matching", await Refused("package_install", new { package = "seaborn", version = "0.13.2" }, approve: true));
        await Refused("package_install", new { package = "--index-url=http://bad.example" });
        await Refused("package_install", new { package = "git+https://bad.example/x" });
        await Refused("package_install", new { package = "seaborn", version = "1 --pre" });
        await Refused("package_uninstall", new { package = "-r file" });
    }

    [Fact]
    public async Task Code_asks_and_goes_through_the_sandbox()
    {
        _lab.Engine.On("/api/code/execute", _ => new { stdout = "42\n", stderr = "", exit_code = 0, execution_time_seconds = 0.1, has_figure = false });
        Assert.Contains("42", await Ok("code_run", new { code = "print(42)" }, approve: true));
        Assert.Contains("os.system", await Refused("code_run", new { code = "os.system('x')" })); // Without asking for what it won't run.
        Assert.Single(_lab.Engine.Requests, r => r.Path == "/api/code/execute");
    }

    [Theory]
    [InlineData("model.eval()")]
    [InlineData("df.eval('profit = sales - cost')")]
    [InlineData("found = text_retrieval('visits')")]
    [InlineData("plot_ecosystem(data)")]
    [InlineData("session.exec(select(Visit))")]
    public async Task Names_that_only_look_like_a_blocked_command_are_fine(string code)
    {
        _lab.Engine.On("/api/code/execute", _ => new { stdout = "ran\n", stderr = "", exit_code = 0, execution_time_seconds = 0.1, has_figure = false });
        Assert.Contains("ran", await Ok("code_run", new { code }, approve: true));
    }

    [Theory]
    [InlineData("eval('1 + 1')", "eval(")]
    [InlineData("x=eval('1 + 1')", "eval(")]
    [InlineData("model.eval()\nprint(eval('1 + 1'))", "eval(")]
    [InlineData("import builtins\nbuiltins.eval('1 + 1')", "eval(")]
    [InlineData("__builtins__.exec('x = 1')", "exec(")]
    [InlineData("from os import system\nsystem('dir')", "system(")]
    [InlineData("os.unlink('visits.csv')", "unlink(")]
    [InlineData("import subprocess\nsubprocess.run('dir')", "subprocess.")]
    public async Task Blocked_commands_are_refused_without_asking(string code, string named) =>
        Assert.Contains(named, await Refused("code_run", new { code }));

    [Fact]
    public async Task An_edition_without_scripts_says_so_before_asking()
    {
        _lab.Engine.Managed = true;
        Assert.Contains("doesn't run scripts", await Refused("code_run", new { code = "print(42)" }));
        Assert.Contains("fixed set of Python packages", await Refused("package_install", new { package = "seaborn", version = "0.13.2" }));
        Assert.Contains("fixed set of Python packages", await Refused("package_uninstall", new { package = "seaborn" }));
        Assert.Contains("doesn't run scripts", await Ok("lab_status", new { }));
        Assert.DoesNotContain(_lab.Engine.Requests, r => r.Path.StartsWith("/api/code/"));
    }

    [Fact]
    public async Task The_offline_windows_app_runs_code_itself_and_its_engines_never_do()
    {
        using var lab = new TestLab(services => services.AddScoped<IAuthService, FakeAuth>().AddSingleton(at => ScriptRunnerTests.Portable(at.GetRequiredService<LabWorkspace>().Root)));
        lab.Engine.Managed = true;
        using var window = lab.OpenWindow(_ana);
        Task<LabToolResult> Use(string tool, object arguments) =>
            lab.Get<LabToolRunner>().CallAsync(_caller, tool, JsonSerializer.SerializeToElement(arguments), TimeSpan.FromSeconds(30), default);
        async Task<LabToolResult> Decide(Task<LabToolResult> call, bool approve)
        {
            while (lab.Get<LabCalls>().WaitingFor(_ana.UserId).Count == 0) { if (call.IsCompleted) Assert.Fail((await call).Text); await Task.Delay(5); }
            lab.Get<LabCalls>().Decide(_ana.UserId, lab.Get<LabCalls>().WaitingFor(_ana.UserId)[0].Id, approve);
            return await call;
        }
        var write = new { code = "open('made.txt', 'w').write('x'); print(6 * 7)" };
        Assert.True((await Decide(Use("code_run", write), approve: false)).IsError);
        Assert.False(File.Exists(lab.Folder["work/made.txt"]));
        Assert.Contains("42", (await Decide(Use("code_run", write), approve: true)).Text);
        Assert.True(File.Exists(lab.Folder["work/made.txt"]));
        Assert.Contains("this lab has no r", (await Use("code_run", new { code = "1", language = "r" })).Text, StringComparison.OrdinalIgnoreCase);
        var status = (await Use("lab_status", new { })).Text;
        Assert.DoesNotContain("This edition", status);

        var packages = window.ServiceProvider.GetRequiredService<IPackageManagerService>();
        Assert.Null(await packages.WhyNotAsync());
        Assert.Contains(await packages.ListPackagesAsync(), p => p.BuiltIn);
        // Extensions reach these services without any question, so nothing runs there.
        await Assert.ThrowsAnyAsync<Exception>(() => lab.Get<IPythonExecutionService>().ExecuteAsync("print(1)"));
        Assert.DoesNotContain(lab.Engine.Requests, r => r.Path is "/api/code/packages" or "/api/code/packages/install");
    }

    [Fact]
    public async Task Pages_get_the_same_answer_in_an_edition_without_scripts()
    {
        _lab.Engine.Managed = true;
        var ran = await _window.ServiceProvider.GetRequiredService<IExecutionSandbox>().ExecuteSecureAsync("print(42)", "python");
        Assert.False(ran.IsSuccess);
        Assert.Contains("doesn't run scripts", ran.Stderr);
        var packages = _window.ServiceProvider.GetRequiredService<IPackageManagerService>();
        Assert.Contains("fixed set", (await packages.InstallAsync("seaborn")).Message);
        Assert.Contains("fixed set", (await packages.UninstallAsync("seaborn")).Message);
        _lab.Engine.Managed = false;
        Assert.Null(await packages.WhyNotAsync());
    }

    [Fact]
    public async Task Outliers_offer_only_methods_that_are_real()
    {
        Assert.Contains("iqr", await Refused("dataset_outliers", new { dataset = "visits", method = "isolation_forest" }));
        await _lab.ImportAsync("visits", "n,m\n" + string.Concat(Enumerable.Range(0, 30).Select(i => $"{i % 5},1\n")) + "900,1\n");
        Assert.Contains("900", await Ok("dataset_outliers", new { dataset = "visits", method = "iqr" }));
    }

    [Fact]
    public async Task Status_of_a_call_is_told_without_filling_the_log()
    {
        await Ok("project_create", new { name = "Shop" });
        var id = LastId;
        Assert.Contains("Shop", await Ok("call_status", new { call_id = id }));
        Assert.Equal(id, LastId);
        await Refused("call_status", new { call_id = "nothing" });
    }

    [Fact]
    public async Task Engine_control_asks_and_says_when_it_is_not_available() =>
        await Refused("runtime_control", new { engine = "python", action = "start" });

    public void Dispose()
    {
        _window.Dispose();
        _lab.Dispose();
    }
}
