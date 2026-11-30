using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RoslynMcp;

/// <summary>
/// Lists the tools in one fixed order instead of whatever order the SDK enumerates them in.
///
/// Why: the order of the tool list is part of the prompt a model sees, and some models are sensitive
/// to it. Upgrading the MCP SDK from 0.6 to 2.4 reshuffled the list (nothing else a model sees
/// changed) and that alone flipped one model from applying deletes to only ever previewing them.
/// Fixing the order makes it a deliberate, reviewable choice that survives SDK upgrades.
///
/// The order follows a typical session: load, find your way around, analyse, then change things.
/// A tool missing from the list (a new one) goes at the end; a test makes sure every tool is listed.
/// </summary>
public static class ToolOrder
{
    public static readonly IReadOnlyList<string> Names =
    [
        // Setup
        "load_solution",
        "list_projects",
        // Navigate and read
        "symbol_search",
        "document_outline",
        "get_symbol_info",
        "go_to_definition",
        "find_references",
        "find_callers",
        "find_implementations",
        "get_type_hierarchy",
        // Analyse (read-only)
        "get_diagnostics",
        "find_unused_members",
        "find_unused_parameters",
        "analyze_change_impact",
        "list_code_fixes",
        // Change code
        "rename_symbol_preview",
        "apply_rename",
        "change_signature",
        "delete_member",
        "apply_code_fix",
        "extract_interface",
        "implement_interface",
        "implement_abstract",
        "generate_overrides",
        "move_type_to_file",
        "move_type_to_namespace",
        "rename_namespace",
    ];

    private static readonly Dictionary<string, int> Rank =
        Names.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i);

    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> Create(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) => async (context, cancellationToken) =>
    {
        var result = await next(context, cancellationToken);
        result.Tools = Sort(result.Tools);
        return result;
    };

    /// <summary>Stable sort by <see cref="Names"/>; unknown tools keep their relative order at the end.</summary>
    public static List<Tool> Sort(IEnumerable<Tool> tools) =>
        tools.Select((tool, i) => (tool, i))
             .OrderBy(x => Rank.TryGetValue(x.tool.Name, out var r) ? r : Names.Count)
             .ThenBy(x => x.i)
             .Select(x => x.tool)
             .ToList();
}
