using System.Text;
using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Sqlite;
using AimranDataScienceLab.Engine.Data;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class DatasetServiceTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly FakeEngine _engine = new();
    private readonly SqliteConnectionFactory _db;
    private readonly LabWorkspace _workspace;
    private readonly SqliteDatasetService _datasets;

    public DatasetServiceTests()
    {
        _db = new SqliteConnectionFactory(_folder["lab.db"]);
        DatabaseInitializer.Initialize(_db);
        _workspace = new LabWorkspace(_folder["work"]);
        _datasets = new SqliteDatasetService(_db, _workspace, _engine.Client());
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _folder.Dispose();
    }

    [Fact]
    public async Task Import_copies_the_file_and_records_true_counts()
    {
        var source = _folder.Write("orders.csv", "city,n\nPune,12\nDelhi,9\n");
        var dataset = await _datasets.CreateAsync("Orders", source, "test");
        Assert.Equal((2, 2), (dataset.RowCount, dataset.ColumnCount));
        Assert.Equal("datasets/Orders.csv", _workspace.Relative(dataset.FilePath));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(dataset.FilePath));
        Assert.Equal(dataset.FilePath, (await _datasets.GetByIdAsync(dataset.Id))!.FilePath);
    }

    [Fact]
    public async Task Import_uses_a_workspace_file_in_place()
    {
        var path = _folder.Write("work/orders.csv", "a,b\n1,2\n");
        Assert.Equal(path, (await _datasets.ImportFromFileAsync(path)).FilePath);
    }

    [Fact]
    public async Task Import_turns_odd_text_into_standard_csv_and_leaves_the_source_alone()
    {
        byte[] bytes = [.. "name;n;\nZo"u8, 0xEB, .. ";1;\n"u8];
        var source = _folder.Write("export.csv", bytes);
        var dataset = await _datasets.CreateAsync("Export", source);
        Assert.Equal("name,n\nZoë,1\n", File.ReadAllText(dataset.FilePath, Encoding.UTF8));
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }

    [Fact]
    public async Task Failed_import_records_nothing_and_leaves_no_copy()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => _datasets.CreateAsync("Gone", _folder["missing.csv"]));
        await Assert.ThrowsAsync<InvalidDataException>(() => _datasets.CreateAsync("Bad", _folder.Write("bad.csv", "a,b\n1,2,3\n")));
        await Assert.ThrowsAsync<InvalidDataException>(() => _datasets.CreateAsync("Pdf", _folder.Write("x.pdf", "x")));
        Assert.Empty(await _datasets.GetAllAsync());
        Assert.Empty(Directory.EnumerateFiles(_workspace.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Excel_is_read_through_the_engine()
    {
        _engine.On("/api/tables/preview", body => new
        {
            columns = new[] { "a", "b" },
            rows = new[] { new[] { "1", "2" } },
            total_rows = 40
        });
        var dataset = await _datasets.CreateAsync("Book", _folder.Write("book.xlsx", "x"));
        Assert.Equal((40, 2, DatasetFormat.Excel), (dataset.RowCount, dataset.ColumnCount, dataset.Format));
        var preview = await _datasets.GetPreviewAsync(dataset.Id, 1);
        Assert.Equal(["1", "2"], preview.Rows[0]);
        Assert.Equal(dataset.FilePath, _engine.Requests[^1].Body.GetProperty("dataset_path").GetString());
    }

    [Fact]
    public async Task Preview_returns_real_columns()
    {
        var dataset = await _datasets.CreateAsync("Orders", _folder.Write("o.csv", "city,n\nPune,12\nDelhi,9\n"));
        var preview = await _datasets.GetPreviewAsync(dataset.Id, 1);
        Assert.Equal(["city", "n"], preview.Columns);
        Assert.Equal(["Pune", "12"], Assert.Single(preview.Rows));
        Assert.Equal(2, preview.TotalRows);
    }

    [Fact]
    public async Task New_version_keeps_the_old_one()
    {
        var first = await _datasets.CreateAsync("Orders", _folder.Write("o.csv", "a,b\n1,2\n3,4\n"));
        var second = await _datasets.CreateVersionAsync(first.Id, _folder.Write("work/datasets/next.csv", "a,b\n1,2\n"));
        Assert.Equal((2, 1), (second.Version, second.RowCount));
        Assert.Equal(2, (await _datasets.GetByIdAsync(first.Id))!.RowCount);
    }

    [Fact]
    public async Task Versions_keep_counting_when_an_older_one_is_changed_again()
    {
        var first = await _datasets.CreateAsync("Orders", _folder.Write("o.csv", "a,b\n1,2\n"));
        var path = _folder.Write("work/datasets/next.csv", "a,b\n1,2\n");
        Assert.Equal(2, (await _datasets.CreateVersionAsync(first.Id, path)).Version);
        Assert.Equal(3, (await _datasets.CreateVersionAsync(first.Id, path)).Version);
    }

    [Fact]
    public async Task Import_accepts_the_path_that_windows_copies()
    {
        var source = _folder.Write("orders.csv", "a,b\n1,2\n");
        Assert.Equal(1, (await _datasets.CreateAsync("Orders", $" \"{source}\" ")).RowCount);
    }

    [Fact]
    public async Task A_short_path_means_the_labs_folder()
    {
        var path = _folder.Write("work/raw/orders.csv", "a,b\n1,2\n");
        Assert.Equal(path, (await _datasets.CreateAsync("Orders", "raw/orders.csv")).FilePath);
    }
}
