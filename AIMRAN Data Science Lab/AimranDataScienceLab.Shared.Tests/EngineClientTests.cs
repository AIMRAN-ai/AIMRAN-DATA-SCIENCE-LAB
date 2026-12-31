using System.Net;
using System.Text.Json;
using AimranDataScienceLab.Gateway;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class EngineClientTests
{
    private static readonly TrainModelRequest Train = new() { DatasetPath = "a.csv", Algorithm = "ridge", Framework = "scikit-learn" };

    [Fact]
    public async Task Detail_text_becomes_the_message()
    {
        var engine = new FakeEngine().Fail("/api/models/train", HttpStatusCode.UnprocessableEntity, "Remove rows with missing labels before training.");
        var error = await Assert.ThrowsAsync<EngineRequestException>(() => engine.Client().TrainModelAsync(Train));
        Assert.Equal("Remove rows with missing labels before training.", error.Message);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("[true]", true)] // As R writes it.
    [InlineData("false", false)]
    [InlineData("null", false)]
    public async Task Health_says_whether_the_engine_is_managed(string value, bool managed)
    {
        var health = await new FakeEngine().On("/health", _ => new { status = "healthy", managed = JsonDocument.Parse(value).RootElement }).Client().CheckHealthAsync();
        Assert.True(health.IsHealthy);
        Assert.Equal(managed, health.Managed);
    }

    [Fact]
    public async Task Health_of_another_program_is_not_an_error()
    {
        var health = await new FakeEngine().On("/health", _ => "ok").Client().CheckHealthAsync();
        Assert.False(health.Managed);
    }

    [Fact]
    public async Task Validation_list_becomes_readable()
    {
        var engine = new FakeEngine().Fail("/api/models/train", HttpStatusCode.UnprocessableEntity,
            new[] { new { loc = new object[] { "body", "train_test_split" }, msg = "Input should be less than 1" } });
        var error = await Assert.ThrowsAsync<EngineRequestException>(() => engine.Client().TrainModelAsync(Train));
        Assert.Equal("train_test_split: Input should be less than 1", error.Message);
    }

    [Fact]
    public async Task Stopped_engine_says_to_start_it()
    {
        var error = await Assert.ThrowsAsync<EngineRequestException>(() => new FakeEngine { Stopped = true }.Client().TrainModelAsync(Train));
        Assert.Contains("isn't running", error.Message);
        Assert.Contains("Runtimes", error.Message);
    }

    [Fact]
    public async Task A_different_data_folder_is_explained()
    {
        var engine = new FakeEngine().Fail("/api/models/train", HttpStatusCode.Forbidden, "Dataset must be under AIMRAN_DATA_DIR.");
        var error = await Assert.ThrowsAsync<EngineRequestException>(() => engine.Client().TrainModelAsync(Train));
        Assert.Contains("different data folder", error.Message);
    }

    [Fact]
    public async Task Short_calls_time_out_and_long_ones_do_not()
    {
        var engine = new FakeEngine { Delay = TimeSpan.FromMilliseconds(400) }
            .On("/api/models/train", _ => new { model_path = "m", metrics = new { r2 = 1.0 }, task = "regression" })
            .On("/api/profiling/profile", _ => new { row_count = 1, column_count = 1, columns = Array.Empty<object>(), quality_score = 1 });
        var client = engine.Client(new() { Timeout = TimeSpan.FromMilliseconds(50), LongTimeout = TimeSpan.FromSeconds(20) });
        Assert.Equal("m", (await client.TrainModelAsync(Train)).ModelPath);
        var error = await Assert.ThrowsAsync<EngineRequestException>(() => client.ProfileDatasetAsync("a.csv"));
        Assert.Contains("too long", error.Message);
    }

    [Fact]
    public async Task Cancelling_is_not_reported_as_a_timeout()
    {
        using var stop = new CancellationTokenSource(50);
        var engine = new FakeEngine { Delay = TimeSpan.FromSeconds(5) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.Client().TrainModelAsync(Train, stop.Token));
    }
}
