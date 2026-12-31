using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Services;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class DeletionTests : IDisposable
{
    private readonly TestLab _lab = new();

    private Deletions Deletions => _lab.Get<Deletions>();
    private IExperimentService Experiments => _lab.Get<IExperimentService>();
    private IModelService Models => _lab.Get<IModelService>();
    private IProjectService Projects => _lab.Get<IProjectService>();

    private async Task<(Dataset Sales, Project Shop, Experiment Baseline)> WorkAsync(int models)
    {
        var sales = await _lab.ImportAsync("Sales", "a,b\n1,2\n");
        var shop = await Projects.CreateAsync("Shop", _lab.Folder["work"]);
        var baseline = await Experiments.CreateAsync("Baseline", shop.Id, sales.Id);
        for (var i = 1; i <= models; i++) await Models.RegisterAsync($"Model {i}", baseline.Id, "ridge", "scikit-learn", $"{i}.skops");
        return (sales, shop, baseline);
    }

    [Fact]
    public async Task A_dataset_names_the_work_that_goes_with_it()
    {
        var (sales, _, _) = await WorkAsync(models: 2);
        var deletion = Deletions.Of(sales);
        Assert.Equal("Delete Sales v1?", deletion.Question);
        var loses = await deletion.Loses();
        Assert.Contains("also deletes 1 experiment (Baseline) and 2 models (", loses);
        Assert.Contains("Model 1 v1", loses);
        Assert.Contains("Its file stays in the lab's folder.", loses);

        await deletion.Run();
        Assert.Empty(await _lab.Datasets.GetAllAsync());
        Assert.Empty(await Experiments.GetAllAsync());
        Assert.Empty(await Models.GetAllAsync());
        Assert.True(File.Exists(sales.FilePath));
    }

    [Fact]
    public async Task A_project_names_the_work_that_goes_with_it_and_keeps_the_datasets()
    {
        var (_, shop, _) = await WorkAsync(models: 7);
        var deletion = Deletions.Of(shop);
        var loses = await deletion.Loses();
        Assert.Contains("1 experiment (Baseline) and 7 models (", loses);
        Assert.Contains(" and 2 more)", loses);
        Assert.Contains("Datasets stay.", loses);

        await deletion.Run();
        Assert.Empty(await Projects.GetAllAsync());
        Assert.Empty(await Models.GetAllAsync());
        Assert.Single(await _lab.Datasets.GetAllAsync());
    }

    [Fact]
    public async Task An_experiment_names_its_models()
    {
        var (_, _, baseline) = await WorkAsync(models: 1);
        var deletion = Deletions.Of(baseline);
        Assert.Contains("also deletes 1 model (Model 1 v1).", await deletion.Loses());
        await deletion.Run();
        Assert.Empty(await Models.GetAllAsync());
        Assert.Single(await Projects.GetAllAsync());
    }

    [Fact]
    public async Task What_goes_with_it_is_counted_again_when_asked_again()
    {
        var (sales, _, baseline) = await WorkAsync(models: 0);
        var deletion = Deletions.Of(sales);
        var before = await deletion.Loses();
        Assert.DoesNotContain("model", before);
        await Models.RegisterAsync("Late", baseline.Id, "ridge", "scikit-learn", "late.skops");
        Assert.Contains("1 model (Late v1)", await deletion.Loses());
    }

    [Fact]
    public async Task A_model_only_says_that_it_cannot_come_back()
    {
        await WorkAsync(models: 1);
        var model = Assert.Single(await Models.GetAllAsync());
        var deletion = Deletions.OfModel(model.Id, model.Name, model.Version);
        Assert.Equal(("Delete the model Model 1 v1?", "This can't be undone."), (deletion.Question, await deletion.Loses()));
        await deletion.Run();
        Assert.Empty(await Models.GetAllAsync());
    }

    public void Dispose() => _lab.Dispose();
}
