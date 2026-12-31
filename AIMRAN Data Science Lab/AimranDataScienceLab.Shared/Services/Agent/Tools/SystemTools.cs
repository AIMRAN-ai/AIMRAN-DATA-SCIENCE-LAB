using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services.Local;
using AIMRAN_Data_Science_Lab.Services.Marketplace;
using AimranDataScienceLab.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

internal static class SystemTools
{
    private static readonly ToolParameter CallId = new("call_id", ToolType.Text, "The call_id from the earlier result.", Required: true);
    private static readonly ToolParameter Package = new("package", ToolType.Text, "The package's name on PyPI.", Required: true);

    public static readonly LabTool[] All =
    [
        new("lab_status", "Lab status", "Says who is signed in, where the lab's folder is, which engines run, and how much is in the lab. Call this first.",
            [], AimranPermission.ViewDatasets, ToolRisk.Free,
            LabTools.Read("Check the lab", async (context, ct) => LabTools.Json(new
            {
                User = context.User.Username, context.User.Role, Folder = context.Get<LabWorkspace>().Root,
                Engines = (await context.Get<RuntimeMonitor>().ReadAsync()).Select(r => new { r.Name, r.State, r.Detail }),
                Isolated = RuntimeMonitor.Isolated ? "The engines can't open the lab's files, so cleaning, charts and training don't work here." : null,
                Scripts = await context.Get<IExecutionSandbox>().WhyNotAsync("python", ct), Packages = await context.Get<IPackageManagerService>().WhyNotAsync(ct),
                Datasets = (await context.Get<IDatasetService>().GetAllAsync(ct)).Count,
                Projects = (await context.Get<IProjectService>().GetAllAsync(ct)).Count,
                Models = (await context.Get<IModelService>().GetAllAsync(ct)).Count
            }))),

        new("call_status", "Result of an earlier call", "Returns the result of a call that waited for approval or was still running.",
            [CallId], AimranPermission.ViewDatasets, ToolRisk.Free, (_, _) => throw new InvalidOperationException("Answered without running."))
        {
            Answer = (context, patience, ct) => context.Get<LabCalls>().StatusAsync(context.Caller, context.Arguments.Text("call_id")!, patience, ct)
        },

        new("undo", "Undo", "Takes back an earlier change. Refused when the same thing was changed again since.", [CallId], AimranPermission.ViewDatasets, ToolRisk.Undoable,
            (context, _) =>
            {
                var id = context.Arguments.Text("call_id")!;
                var what = context.Get<ActivityLog>().Recent(context.User.UserId, 1000).FirstOrDefault(a => a.Id == id)?.Summary;
                return Task.FromResult(new LabAction(what is null ? "Undo" : $"Undo: {what}", async (running, _) =>
                {
                    await running.Get<UndoStore>().UndoAsync(running.User.UserId, id);
                    return new LabToolResult("Undone.");
                }));
            }),

        new("package_list", "List Python packages", "Lists the Python packages that the lab's code can use.", [], AimranPermission.ViewDatasets, ToolRisk.Free,
            LabTools.Read("List the Python packages", async (context, ct) =>
                LabTools.Json((await context.Get<IPackageManagerService>().ListPackagesAsync(ct)).Select(p => $"{p.Name} {p.Version}")))),

        new("package_install", "Install a Python package", "Installs a package from PyPI, for the code that the lab runs.",
            [Package, new("version", ToolType.Text, "The exact version. The newest if left out.")], AimranPermission.InstallExtension, ToolRisk.Ask,
            async (context, ct) =>
            {
                var (name, version) = (PackageName(context), context.Arguments.Text("version"));
                if (await context.Get<IPackageManagerService>().WhyNotAsync(ct) is { } why) throw new InvalidOperationException(why);
                if (version is not null && !ScriptRunner.Version().IsMatch(version)) throw new InvalidOperationException("Give a version number, such as 1.4.2.");
                // The version is settled now, so what is installed is what the person approved.
                version ??= (await context.Get<PythonPackageIndex>().FindAsync(name, ct))?.Version ?? throw new InvalidOperationException($"PyPI has no package called {name}.");
                return new LabAction($"Install the Python package {name} {version}, and what it needs, from PyPI. Its code will run on this computer.",
                    async (running, stop) => Told(await running.Get<IPackageManagerService>().InstallAsync(name, version, stop)));
            }),

        new("package_uninstall", "Remove a Python package", "Removes a package that was added to the lab.", [Package], AimranPermission.InstallExtension, ToolRisk.Ask,
            async (context, ct) =>
            {
                var name = PackageName(context);
                if (await context.Get<IPackageManagerService>().WhyNotAsync(ct) is { } why) throw new InvalidOperationException(why);
                return new LabAction($"Remove the Python package {name}. Work that uses it will stop working.",
                    async (running, stop) => Told(await running.Get<IPackageManagerService>().UninstallAsync(name, stop)));
            }),

        new("code_run", "Run code", "Runs Python or R code in the lab's folder and returns what it prints, and the last chart it drew. Each run starts afresh and may take 5 minutes. The person sees the code first. Prefer the other tools when one fits.",
            [new("code", ToolType.Text, "The code.", Required: true), new("language", ToolType.Text, "python if left out.", Choices: ["python", "r"])], AimranPermission.ExecutePython, ToolRisk.Ask,
            async (context, ct) =>
            {
                var language = context.Arguments.Text("language") ?? "python";
                if (await context.Get<IExecutionSandbox>().WhyNotAsync(language, ct) is { } why) throw new InvalidOperationException(why + " Use the lab's other tools.");
                var checkedCode = context.Get<IExecutionSandbox>().Validate(context.Arguments.Text("code")!, ExecutionPolicy.Notebook);
                if (!checkedCode.IsAllowed) throw new InvalidOperationException($"The lab doesn't run this code. {string.Join(" ", checkedCode.Violations)}");
                return new LabAction($"Run this {(language == "r" ? "R" : "Python")} code. It can do what you can do on this computer, such as read, change and delete files.", async (running, stop) =>
                {
                    var result = await running.Get<IExecutionSandbox>().ExecuteSecureAsync(running.Arguments.Text("code")!, language, ct: stop);
                    var text = result.Stdout + (result.Stderr.Length > 0 ? $"\n[Errors and warnings]\n{result.Stderr}" : "");
                    return new LabToolResult(text.Trim().Length > 0 ? text : "The code ran and printed nothing.", !result.IsSuccess,
                        result.FigureBase64 is { Length: > 0 } figure ? Convert.FromBase64String(figure) : null);
                });
            }),

        new("runtime_control", "Start or stop an engine", "Starts, stops or restarts one of the lab's engines. Cleaning, charts and training need the python engine.",
            [
                new("engine", ToolType.Text, "The engine.", Required: true, Choices: ["python", "rust", "r"]),
                new("action", ToolType.Text, "What to do.", Required: true, Choices: ["start", "stop", "restart"])
            ], AimranPermission.ConfigureSystem, ToolRisk.Ask,
            (context, _) =>
            {
                if (context.Services.GetService<IEngineManager>() is null) throw new InvalidOperationException("This lab doesn't manage its engines. Start them outside it.");
                var (engine, action) = (Enum.Parse<ExternalEngine>(context.Arguments.Text("engine")!, ignoreCase: true), context.Arguments.Text("action")!);
                return Task.FromResult(new LabAction($"{char.ToUpperInvariant(action[0])}{action[1..]} the {engine} engine", async (running, ct) =>
                {
                    var manager = running.Get<IEngineManager>();
                    var worked = await (action switch
                    {
                        "start" => manager.StartEngineAsync(engine, ct),
                        "stop" => manager.StopEngineAsync(engine, ct),
                        _ => manager.RestartEngineAsync(engine, ct)
                    });
                    var all = await manager.GetStatusAsync();
                    var status = engine switch { ExternalEngine.Python => all.Python, ExternalEngine.Rust => all.Rust, _ => all.R };
                    return new LabToolResult(worked ? $"The {engine} engine is {status.Status.ToString().ToLowerInvariant()}."
                        : $"The {engine} engine couldn't {action}. {status.ErrorMessage}", !worked);
                }));
            })
    ];

    private static string PackageName(LabToolContext context) =>
        context.Arguments.Text("package") is { } name && PythonPackageIndex.IsName(name) ? name
            : throw new InvalidOperationException("Give only the package's name on PyPI, such as seaborn. Addresses and options aren't allowed.");

    private static LabToolResult Told(PackageActionResult result) => new(result.Message, !result.Success);
}
