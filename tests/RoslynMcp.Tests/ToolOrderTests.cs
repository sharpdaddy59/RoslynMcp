using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace RoslynMcp.Tests;

public class ToolOrderTests
{
    // Tool names as the SDK derives them: [McpServerTool] methods, snake_case, unless Name is set.
    private static IEnumerable<string> RegisteredToolNames() =>
        typeof(ToolOrder).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => (m, attr: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(x => x.attr is not null)
            .Select(x => x.attr!.Name ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(x.m.Name.Replace("Async", "")));

    [Fact]
    public void Every_registered_tool_has_a_place_in_the_order_and_nothing_else_does()
    {
        ToolOrder.Names.Should().OnlyHaveUniqueItems();
        ToolOrder.Names.Should().BeEquivalentTo(RegisteredToolNames(),
            "a new tool must be given a deliberate position in ToolOrder.Names");
    }

    [Fact]
    public void Sorts_known_tools_by_the_order_and_puts_unknown_ones_last_in_their_original_order()
    {
        var input = new[] { "zeta_new", "delete_member", "alpha_new", "load_solution", "find_unused_members" }
            .Select(n => new Tool { Name = n }).ToList();

        ToolOrder.Sort(input).Select(t => t.Name).Should().Equal(
            "load_solution", "find_unused_members", "delete_member", "zeta_new", "alpha_new");
    }

    [Fact]
    public void Starts_with_load_solution()
    {
        ToolOrder.Names[0].Should().Be("load_solution");
    }
}
