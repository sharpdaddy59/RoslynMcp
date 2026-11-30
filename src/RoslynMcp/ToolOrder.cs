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
/// The order is the one v2.2.0 (MCP SDK 0.6) happened to produce. It looks arbitrary, but it is the
/// order every model was benchmarked with, and the one that measured best (a grouped
/// load/navigate/analyse/edit order and the SDK 2.4 order both did worse on Qwen3-30B).
/// Change it only with a re-run of the local-model benchmark.
/// A tool missing from the list (a new one) goes at the end; a test makes sure every tool is listed.
/// </summary>
public static class ToolOrder
{
    public static readonly IReadOnlyList<string> Names =
    [
        "generate_overrides",
        "extract_interface",
        "list_projects",
        "rename_namespace",
        "find_references",
        "find_unused_members",
        "symbol_search",
        "find_implementations",
        "implement_abstract",
        "find_callers",
        "apply_code_fix",
        "get_symbol_info",
        "find_unused_parameters",
        "delete_member",
        "document_outline",
        "implement_interface",
        "get_diagnostics",
        "move_type_to_namespace",
        "list_code_fixes",
        "load_solution",
        "go_to_definition",
        "rename_symbol_preview",
        "change_signature",
        "move_type_to_file",
        "analyze_change_impact",
        "apply_rename",
        "get_type_hierarchy",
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
