using System.Text.Json;
using FluentAssertions;
using Microsoft.Build.Locator;
using ModelContextProtocol.Protocol;
using RoslynMcp.Tools;
using Xunit;

namespace RoslynMcp.Tests;

/// <summary>
/// A stale position that lands exactly on a different declaration's name is refused until a result shows the file
/// again. Uses a temporary file whose members all start at the same column, so positions collide after a delete.
/// </summary>
[Collection("workspace")]
public class StaleWrongTargetTests : IAsyncLifetime
{
    private static readonly string SolutionPath = Path.GetFullPath(
        Path.Combine(TestPaths.RepoRoot, "fixtures", "FixtureSolution", "FixtureSolution.slnx"));
    private static readonly string TargetFile = Path.GetFullPath(
        Path.Combine(TestPaths.RepoRoot, "fixtures", "FixtureSolution", "FixtureLib", "StaleTarget.cs"));

    private const string Source = """
        namespace FixtureLib;

        public class StaleTarget
        {
            public int First() => 1;

            public int Second() => 2;

            public int Third() => 3;
        }

        """;

    static StaleWrongTargetTests()
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
    }

    public async Task InitializeAsync()
    {
        await File.WriteAllTextAsync(TargetFile, Source);
        ToolCallFilter.TrackEdits("load_solution", null, Text("{}"));  // clears tracked edits
        await SolutionTools.LoadSolution(SolutionPath);
    }

    public async Task DisposeAsync()
    {
        File.Delete(TargetFile);
        ToolCallFilter.TrackEdits("load_solution", null, Text("{}"));
        await SolutionTools.LoadSolution(SolutionPath);
    }

    private static CallToolResult Text(string json) => new() { Content = [new TextContentBlock { Text = json }] };

    private static Dictionary<string, JsonElement> Args(object value) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(value))!;

    private static (int Line, int Column) Find(string[] lines, string needle)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var idx = lines[i].IndexOf(needle, StringComparison.Ordinal);
            if (idx >= 0) return (i + 1, idx + 1);
        }
        throw new InvalidOperationException($"'{needle}' not found");
    }

    /// <summary>Deletes First as the filter would; returns the pre-edit lines.</summary>
    private static async Task<string[]> DeleteFirstAsync()
    {
        var lines = await File.ReadAllLinesAsync(TargetFile);
        var (line, column) = Find(lines, "First()");
        var args = Args(new { filePath = TargetFile, line, column });
        (await ToolCallFilter.CheckWrongTargetAsync("delete_member", args)).Should().BeNull();
        var before = WorkspaceHost.Current;
        var result = Text(await DeletionTools.DeleteMember(TargetFile, line, column));
        ToolCallFilter.MarkSeen(result);
        ToolCallFilter.TrackEdits("delete_member", args, result, before);
        ((TextContentBlock)result.Content[0]).Text.Should().Contain("\"applied\":true");
        return lines;
    }

    [Fact]
    public async Task Refuses_a_stale_position_that_now_lands_on_a_different_member()
    {
        var oldLines = await DeleteFirstAsync();
        var newLines = await File.ReadAllLinesAsync(TargetFile);
        var (line, column) = Find(oldLines, "Second()");
        Find(newLines, "Third()").Should().Be((line, column), "the fixture is laid out so positions collide");

        var refusal = await ToolCallFilter.CheckWrongTargetAsync("delete_member", Args(new { filePath = TargetFile, line, column }));

        refusal.Should().StartWith($"Refused, this call did nothing: line {line}, column {column} of StaleTarget.cs is now on method 'FixtureLib.StaleTarget.Third()'")
            .And.Contain("was on method 'FixtureLib.StaleTarget.Second()'")
            .And.Contain("call delete_member with fullyQualifiedName: \"FixtureLib.StaleTarget.Second\"")
            .And.Contain("fullyQualifiedName: \"FixtureLib.StaleTarget.Third\"");
    }

    [Fact]
    public async Task Repeating_a_delete_at_the_same_position_is_refused_and_says_the_member_is_gone()
    {
        var oldLines = await DeleteFirstAsync();
        var (line, column) = Find(oldLines, "First()");

        var refusal = await ToolCallFilter.CheckWrongTargetAsync("delete_member", Args(new { filePath = TargetFile, line, column }));

        refusal.Should().Contain("now on method 'FixtureLib.StaleTarget.Second()'")
            .And.Contain("'FixtureLib.StaleTarget.First()': it is no longer in the solution");
    }

    [Fact]
    public async Task Lets_the_call_through_once_a_result_has_shown_the_file_again()
    {
        var oldLines = await DeleteFirstAsync();
        var (line, column) = Find(oldLines, "Second()");

        ToolCallFilter.MarkSeen(Text(await SearchTools.DocumentOutline(TargetFile)));

        (await ToolCallFilter.CheckWrongTargetAsync("delete_member", Args(new { filePath = TargetFile, line, column })))
            .Should().BeNull();
    }
}
