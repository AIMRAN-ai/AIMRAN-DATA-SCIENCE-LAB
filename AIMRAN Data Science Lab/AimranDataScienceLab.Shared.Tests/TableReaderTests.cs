using System.Text;
using AIMRAN_Data_Science_Lab.Services.Data;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class TableReaderTests : IDisposable
{
    private readonly TempFolder _folder = new();
    public void Dispose() => _folder.Dispose();

    private Task<TableSlice> Read(string name, string text, int rows = 100) =>
        TableReader.ReadAsync(_folder.Write(name, text), rows);

    [Fact]
    public async Task Reads_columns_and_rows()
    {
        var table = await Read("a.csv", "city,orders\nPune,12\nDelhi,9\n");
        Assert.Equal(["city", "orders"], table.Columns);
        Assert.Equal(["Pune", "12"], table.Rows[0]);
        Assert.Equal(["Delhi", "9"], table.Rows[1]);
        Assert.Equal(2, table.TotalRows);
    }

    [Fact]
    public async Task Reads_quoted_commas_quotes_and_line_breaks()
    {
        var table = await Read("a.csv", "name,note\r\n\"Shah, A\",\"said \"\"hi\"\"\r\ntwice\"\r\nLee,ok\r\n");
        Assert.Equal(["Shah, A", "said \"hi\"\r\ntwice"], table.Rows[0]);
        Assert.Equal(["Lee", "ok"], table.Rows[1]);
    }

    [Fact]
    public async Task Drops_byte_order_mark()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("id,v\n1,2\n")).ToArray();
        var table = await TableReader.ReadAsync(_folder.Write("a.csv", bytes), 10);
        Assert.Equal("id", table.Columns[0]);
    }

    [Theory]
    [InlineData("a;b\n1;2\n")]
    [InlineData("a\tb\n1\t2\n")]
    [InlineData("a|b\n1|2\n")]
    [InlineData("\"a, first\";b\n1;2\n")]
    public async Task Detects_the_separator(string text)
    {
        var table = await Read("a.csv", text);
        Assert.Equal(2, table.Columns.Count);
        Assert.Equal(["1", "2"], table.Rows[0]);
    }

    [Fact]
    public async Task Tsv_keeps_commas_inside_values()
    {
        var table = await Read("a.tsv", "a\tb\n1,5\t2\n");
        Assert.Equal(["1,5", "2"], table.Rows[0]);
    }

    [Fact]
    public async Task Reads_old_windows_text()
    {
        // "Zoë" as Excel's plain "CSV (Comma delimited)" writes it.
        var table = await TableReader.ReadAsync(_folder.Write("a.csv", [.. "name,n\nZo"u8, 0xEB, .. ",1\n"u8]), 10);
        Assert.Equal("Zoë", table.Rows[0][0]);
    }

    [Fact]
    public async Task Rejects_rows_with_more_values_than_the_header()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Read("a.csv", "a,b\n1,2\n1,2,3\n"));
        Assert.Contains("Line 3", error.Message);
        Assert.Contains("3 values", error.Message);
    }

    [Fact]
    public async Task Ignores_empty_trailing_cells()
    {
        var table = await Read("a.csv", "a,b,,\n1,2,,\n3,4,,\n");
        Assert.Equal(["a", "b"], table.Columns);
        Assert.Equal(["3", "4"], table.Rows[1]);
    }

    [Fact]
    public async Task Pads_short_rows_and_skips_blank_lines()
    {
        var table = await Read("a.csv", "a,b,c\n1\n\n4,5,6\n");
        Assert.Equal(["1", "", ""], table.Rows[0]);
        Assert.Equal(2, table.TotalRows);
    }

    [Fact]
    public async Task Names_blank_and_repeated_columns()
    {
        var table = await Read("a.csv", "x,,x\n1,2,3\n");
        Assert.Equal(["x", "column_2", "x_2"], table.Columns);
    }

    [Fact]
    public async Task Rejects_a_quote_that_never_closes()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Read("a.csv", "a,b\n1,\"open\n2,3\n"));
        Assert.Contains("Line 2", error.Message);
    }

    [Fact]
    public async Task Counts_all_rows_but_returns_only_the_first()
    {
        var text = "n\n" + string.Join("\n", Enumerable.Range(1, 5000)) + "\n";
        var table = await Read("a.csv", text, rows: 3);
        Assert.Equal(3, table.Rows.Count);
        Assert.Equal(5000, table.TotalRows);
    }

    [Fact]
    public async Task Reads_json_records()
    {
        var table = await Read("a.json", """[{"a":1.50,"b":"x"},{"b":null,"c":true},{"a":2,"c":{"k":[1]}}]""");
        Assert.Equal(["a", "b", "c"], table.Columns);
        Assert.Equal(["1.50", "x", ""], table.Rows[0]);
        Assert.Equal(["", "", "true"], table.Rows[1]);
        Assert.Equal("""{"k":[1]}""", table.Rows[2][2]);
    }

    [Theory]
    [InlineData("a.csv", "")]
    [InlineData("a.json", "{\"a\":1}")]
    [InlineData("a.json", "not json")]
    [InlineData("a.pdf", "x")]
    public async Task Says_what_is_wrong_with_an_unreadable_file(string name, string text)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Read(name, text));
        Assert.EndsWith(".", error.Message);
    }

    [Fact]
    public async Task Written_csv_reads_back_the_same()
    {
        string[] columns = ["a", "b"];
        string[][] rows = [["1, 2", "say \"x\""], ["", "line\nbreak"], [" pad ", "é"]];
        await TableReader.WriteCsvAsync(_folder["out.csv"], columns, rows);
        var table = await TableReader.ReadAsync(_folder["out.csv"], 10);
        Assert.Equal(columns, table.Columns);
        Assert.Equal(rows, table.Rows);
    }
}
