using AIMRAN_Data_Science_Lab.Models;

namespace AIMRAN_Data_Science_Lab.Services;

/// <summary>Something a person can delete.</summary>
/// <param name="Question">What the person is asked.</param>
/// <param name="Loses">What is lost. Asked again just before deleting, because the lab can change while the person decides.</param>
/// <param name="Run">Deletes it.</param>
public sealed record Deletion(string Question, Func<Task<string>> Loses, Func<Task> Run, string Button = "Delete")
{
    public Deletion(string question, string loses, Func<Task> run, string button = "Delete") : this(question, () => Task.FromResult(loses), run, button) { }
}

/// <summary>Says what goes along when a record is deleted. The database deletes experiments with their dataset or project, and models with their experiment.</summary>
public sealed class Deletions(IDatasetService datasets, IProjectService projects, IExperimentService experiments, IModelService models)
{
    private const string Final = "This can't be undone.";

    public Deletion Of(Dataset dataset) => new($"Delete {dataset.Name} v{dataset.Version}?",
        async () => $"{await AlongAsync(e => e.DatasetId == dataset.Id)}Its file stays in the lab's folder. {Final}",
        () => datasets.DeleteAsync(dataset.Id));

    public Deletion Of(Project project) => new($"Delete the project {project.Name}?",
        async () => $"{await AlongAsync(e => e.ProjectId == project.Id)}Datasets stay. {Final}",
        () => projects.DeleteAsync(project.Id));

    public Deletion Of(Experiment experiment) => new($"Delete the experiment {experiment.Name}?",
        async () => $"{await AlongAsync(e => e.Id == experiment.Id, itself: true)}{Final}",
        () => experiments.DeleteAsync(experiment.Id));

    public Deletion OfModel(Guid id, string name, int version) => new($"Delete the model {name} v{version}?", Final, () => models.DeleteAsync(id));

    private async Task<string> AlongAsync(Func<Experiment, bool> goes, bool itself = false)
    {
        var work = (await experiments.GetAllAsync()).Where(goes).ToList();
        var made = (await models.GetAllAsync()).Where(m => work.Any(e => e.Id == m.ExperimentId)).Select(m => $"{m.Name} v{m.Version}").ToList();
        List<string> along = [];
        if (work.Count > 0 && !itself) along.Add(Named("experiment", [.. work.Select(e => e.Name)]));
        if (made.Count > 0) along.Add(Named("model", made));
        return along.Count == 0 ? "" : $"This also deletes {string.Join(" and ", along)}. ";
    }

    private static string Named(string what, List<string> names) =>
        $"{names.Count} {what}{(names.Count == 1 ? "" : "s")} ({string.Join(", ", names.Take(5))}{(names.Count > 5 ? $" and {names.Count - 5} more" : "")})";
}
