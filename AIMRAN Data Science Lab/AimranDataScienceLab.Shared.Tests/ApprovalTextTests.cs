using System.Text.Json;
using AIMRAN_Data_Science_Lab.Services.Agent;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class ApprovalTextTests
{
    private static (string Name, string Value)[] Parts(object arguments) => [.. ApprovalText.Parts(JsonSerializer.Serialize(arguments))];

    [Fact]
    public void Text_is_shown_as_written() =>
        Assert.Equal([("code", "if x:\n\tprint('<b>é</b>')")], Parts(new { code = "if x:\n\tprint('<b>é</b>')" }));

    [Fact]
    public void Characters_that_hide_or_reorder_text_are_spelled_out() =>
        Assert.Equal([("code", "a\\u202Eb\\u200Bc\\u0000d\\u000De")], Parts(new { code = "a\u202Eb\u200Bc\0d\re" }));

    [Fact]
    public void Windows_line_ends_are_ordinary() => Assert.Equal([("code", "a\nb")], Parts(new { code = "a\r\nb" }));

    [Fact]
    public void Tag_characters_outside_the_basic_plane_are_spelled_out() =>
        Assert.Equal([("code", "a\\U000E0041b 😀")], Parts(new { code = "a\U000E0041b 😀" }));

    [Fact]
    public void Other_values_are_shown_as_json() =>
        Assert.Equal([("settings", "{\n  \"max_depth\": 3\n}"), ("test_share", "0.2")], Parts(new { settings = new { max_depth = 3 }, test_share = 0.2 }));

    [Fact]
    public void A_summary_stays_on_one_line() => Assert.Equal("Delete a\\u000AApproved", ApprovalText.Line("Delete a\nApproved"));
}
