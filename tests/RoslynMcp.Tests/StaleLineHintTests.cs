using System.Text.Json;
using FluentAssertions;
using Microsoft.Build.Locator;
using ModelContextProtocol.Protocol;
using RoslynMcp.Tools;
using Xunit;

namespace RoslynMcp.Tests;

/// <summary>
/// The stale-line hint: after an applied delete, an error from a call by a pre-edit line number names what used
/// to be at that line, where it is now and the fullyQualifiedName to retry with. Restores the fixture in finally.
/// </summary>
[Collection("workspace")]
public class StaleLineHintTests : IAsyncLifetime
{
    private static readonly string SolutionPath = Path.GetFullPath(
        Path.Combine(TestPaths.RepoRoot, "fixtures", "FixtureSolution", "FixtureSolution.slnx"));
    private static readonly string RemovableFile = Path.GetFullPath(
        Path.Combine(TestPaths.RepoRoot, "fixtures", "FixtureSolution", "FixtureLib", "Removable.cs"));

    static StaleLineHintTests()
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
    }

    public async Task InitializeAsync()
    {
        ToolCallFilter.TrackEdits("load_solution", null, Text("{}"));  // clears tracked edits
        await SolutionTools.LoadSolution(SolutionPath);
    }

    public Task DisposeAsync() => Task.CompletedTask;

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

    /// <summary>Deletes DeadHelper through TrackEdits as the filter would, returning pre-edit positions.</summary>
    private static async Task<string[]> DeleteDeadHelperAsync()
    {
        var lines = await File.ReadAllLinesAsync(RemovableFile);
        var (line, column) = Find(lines, "DeadHelper()");
        var before = WorkspaceHost.Current;
        var result = Text(await DeletionTools.DeleteMember(RemovableFile, line, column));
        ToolCallFilter.TrackEdits("delete_member", Args(new { filePath = RemovableFile, line, column }), result, before);
        ((TextContentBlock)result.Content[0]).Text.Should().Contain("positionsShifted");
        return lines;
    }

    private static async Task<string> ErrorWithHintAsync(int line, int column)
    {
        var error = Text("""{"error":"'string' is not declared in source in the loaded solution."}""");
        await ToolCallFilter.AddFormerSymbolHintAsync(
            "delete_member", Args(new { filePath = RemovableFile, line, column }), error);
        return JsonDocument.Parse(((TextContentBlock)error.Content[0]).Text).RootElement.GetProperty("error").GetString()!;
    }

    [Fact]
    public async Task Names_the_member_that_was_at_a_stale_line_and_the_fullyQualifiedName_to_retry_with()
    {
        var original = await File.ReadAllTextAsync(RemovableFile);
        try
        {
            var oldLines = await DeleteDeadHelperAsync();
            var (line, column) = Find(oldLines, "LooksDead()");

            var message = await ErrorWithHintAsync(line, column);

            message.Should().StartWith($"Stale position, this call did nothing: line {line} of Removable.cs held method 'FixtureLib.Removable.LooksDead()'");
            message.Should().Contain("Next step: call delete_member again with fullyQualifiedName: \"FixtureLib.Removable.LooksDead\"");
            message.Should().EndWith("(Tool said: 'string' is not declared in source in the loaded solution.)");
            var (newLine, _) = Find(await File.ReadAllLinesAsync(RemovableFile), "LooksDead()");
            message.Should().Contain($"now at line {newLine},");

            // The suggested name is one the tools accept.
            var info = await SymbolInfoTools.GetSymbolInfo(fullyQualifiedName: "FixtureLib.Removable.LooksDead");
            info.Should().Contain("LooksDead").And.NotContain("\"error\"");
        }
        finally
        {
            await File.WriteAllTextAsync(RemovableFile, original);
        }
    }

    [Fact]
    public async Task Says_when_the_member_at_a_stale_line_has_since_been_removed()
    {
        var original = await File.ReadAllTextAsync(RemovableFile);
        try
        {
            var oldLines = await DeleteDeadHelperAsync();
            var (line, column) = Find(oldLines, "DeadHelper()");

            var message = await ErrorWithHintAsync(line, column);

            message.Should().StartWith($"Stale position: line {line} of Removable.cs held method 'FixtureLib.Removable.DeadHelper()'")
                .And.Contain("no longer in the solution").And.Contain("This call did nothing.");
            message.Should().NotContain("fullyQualifiedName: ");
        }
        finally
        {
            await File.WriteAllTextAsync(RemovableFile, original);
        }
    }

    [Fact]
    public async Task Leaves_errors_alone_for_files_not_edited_and_for_lines_with_no_declaration()
    {
        var original = await File.ReadAllTextAsync(RemovableFile);
        try
        {
            var plain = await ErrorWithHintAsync(10, 1);  // nothing edited yet
            plain.Should().Be("'string' is not declared in source in the loaded solution.");

            var oldLines = await DeleteDeadHelperAsync();
            var (line, _) = Find(oldLines, "namespace FixtureLib");
            (await ErrorWithHintAsync(line, 1)).Should().Be("'string' is not declared in source in the loaded solution.");
        }
        finally
        {
            await File.WriteAllTextAsync(RemovableFile, original);
        }
    }

    /// <summary>A real positional delete_member call, then the filter's retry step, as Create runs them.</summary>
    private static async Task<(string Text, string? Note, Dictionary<string, JsonElement> Args)> DeleteWithRetryAsync(
        int line, int column)
    {
        var args = Args(new { filePath = RemovableFile, line, column });
        var first = Text(await DeletionTools.DeleteMember(RemovableFile, line, column));
        var (result, note) = await ToolCallFilter.RetryAtFormerSymbolAsync(args, first, async _ =>
            Text(await DeletionTools.DeleteMember(fullyQualifiedName: args["fullyQualifiedName"].GetString())));
        if (note is not null) ToolCallFilter.LeadWithPositionNote(result, note);
        return (((TextContentBlock)result.Content[0]).Text, note, args);
    }

    [Fact]
    public async Task Runs_a_failed_call_at_a_stale_position_on_the_member_that_was_there()
    {
        var original = await File.ReadAllTextAsync(RemovableFile);
        try
        {
            var oldLines = await DeleteDeadHelperAsync();
            var (line, column) = Find(oldLines, "LooksDead()");

            var (text, note, args) = await DeleteWithRetryAsync(line, column);

            note.Should().StartWith($"Stale position adjusted: line {line} of Removable.cs held method 'FixtureLib.Removable.LooksDead()'");
            var json = JsonDocument.Parse(text).RootElement;
            json.EnumerateObject().First().Name.Should().Be("positionAdjusted");
            json.GetProperty("applied").GetBoolean().Should().BeTrue();
            (await File.ReadAllTextAsync(RemovableFile)).Should().NotContain("LooksDead()");
            args.Should().ContainKey("fullyQualifiedName").And.NotContainKey("line");
        }
        finally
        {
            await File.WriteAllTextAsync(RemovableFile, original);
        }
    }

    [Fact]
    public async Task Does_not_retry_when_the_column_was_not_on_the_name_or_the_member_is_gone()
    {
        var original = await File.ReadAllTextAsync(RemovableFile);
        try
        {
            var oldLines = await DeleteDeadHelperAsync();

            var (line, _) = Find(oldLines, "LooksDead()");
            var (text, note, args) = await DeleteWithRetryAsync(line, 1);  // line right, column not on the name
            note.Should().BeNull();
            text.Should().Contain("\"error\"");
            args.Should().ContainKey("line").And.NotContainKey("fullyQualifiedName");

            var (deadLine, deadColumn) = Find(oldLines, "DeadHelper()");
            (_, note, _) = await DeleteWithRetryAsync(deadLine, deadColumn);  // already deleted
            note.Should().BeNull();

            (await File.ReadAllTextAsync(RemovableFile)).Should().Contain("LooksDead()");
        }
        finally
        {
            await File.WriteAllTextAsync(RemovableFile, original);
        }
    }
}
