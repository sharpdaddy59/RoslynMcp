using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcp.Tools;

namespace RoslynMcp;

/// <summary>
/// Runs in front of every tool call. Four jobs, all found by watching small local models drive
/// the server (cpu-llm-bench/roslyn-agent, 2026-11-27):
///
/// 1. Argument coercion. Smaller models routinely send <c>"dryRun": "false"</c>, <c>"line": "12"</c>
///    or an array as a JSON-encoded string. The SDK's binder rejects those with an opaque
///    "An error occurred invoking 'x'", which gives the model nothing to correct, so it retries the
///    same call or gives up. Here such values are converted to the type the schema declares; values
///    that can't be converted produce an error naming the parameter, expected type and value received.
///
/// 2. Auto-load. In 28 of 42 bench runs the model's first call was not load_solution. If no solution
///    is loaded and exactly one candidate can be found, from the call's filePath (nearest ancestor
///    directory containing a .sln/.slnx) or else the server's working directory, it is loaded and the
///    call proceeds, with a note saying so. If the choice is ambiguous, the error lists the candidates.
///
/// 3. Dry-run results lead with the next step. Qwen3-30B (and granite, Qwen3-8B) repeatedly previewed every
///    edit with dryRun:true and then reported the work as done, although the result already said "Nothing
///    was written" in its last field. A dryRun result now starts with a <c>dryRunOnly</c> field naming the
///    call that applies the change.
///
/// 4. Stale positions. After deleting one method, models reuse the next method's line number from a result
///    taken before the delete; it now points at something else. A write result now starts with a
///    <c>positionsShifted</c> field naming the edited files, and an error from a positional call into a file
///    edited earlier in the session says that its line numbers may be stale. Where the server can tell what
///    used to be at that line (it keeps the pre-edit solution), the error names that symbol, where it is now,
///    and the fullyQualifiedName to retry with: Qwen3-8B stopped at the generic note and reported success.
///    It also skipped that named retry, so when the failed call's line and column were exactly on a declaration's
///    name before the edit, nothing is declared there now and the symbol still exists, the call is run again on
///    that symbol by fullyQualifiedName and the result leads with a <c>positionAdjusted</c> note saying so.
///    The reverse case, a stale position that lands exactly on a different declaration's name, would succeed on
///    the wrong member; it is refused (naming both) while no result has shown the file since the edit.
/// </summary>
public static class ToolCallFilter
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Create(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, cancellationToken) =>
    {
        var name = context.Params?.Name ?? "";
        var args = context.Params?.Arguments;

        if (args is { Count: > 0 } && context.MatchedPrimitive is McpServerTool tool)
        {
            var problems = CoerceArguments(tool.ProtocolTool.InputSchema, args);
            if (problems.Count > 0)
            {
                return ErrorResult($"Invalid arguments for '{name}': {string.Join("; ", problems)}.");
            }
        }

        string? autoLoaded = null;
        if (WorkspaceHost.LoadedPath is null && name is not ("load_solution" or ""))
        {
            var filePath = args is not null && args.TryGetValue("filePath", out var fp) && fp.ValueKind == JsonValueKind.String
                ? fp.GetString()
                : null;
            var candidates = FindSolutionCandidates(filePath, Directory.GetCurrentDirectory());
            if (candidates.Count == 1)
            {
                try
                {
                    await WorkspaceHost.LoadAsync(candidates[0], cancellationToken);
                    autoLoaded = candidates[0];
                }
                catch (Exception ex)
                {
                    return ErrorResult($"No solution loaded, and auto-loading {candidates[0]} failed: {ex.Message}. " +
                                       "Call load_solution with the absolute path of a .sln/.slnx/.csproj.");
                }
            }
            else
            {
                return ErrorResult(candidates.Count == 0
                    ? "No solution loaded and none found near the request. Call load_solution with the absolute path " +
                      "of a .sln/.slnx/.csproj first."
                    : "No solution loaded. Call load_solution first with one of: " + string.Join(", ", candidates));
            }
        }

        if (await CheckWrongTargetAsync(name, args, cancellationToken) is { } refusal) return ErrorResult(refusal);

        var before = WorkspaceHost.LoadedPath is null ? null : WorkspaceHost.Current;  // immutable snapshot
        var result = await next(context, cancellationToken);
        string? adjusted = null;
        if (args is not null && context.MatchedPrimitive is McpServerTool called &&
            HasProperty(called.ProtocolTool.InputSchema, "fullyQualifiedName"))
        {
            (result, adjusted) = await RetryAtFormerSymbolAsync(args, result, ct => next(context, ct).AsTask(), cancellationToken);
        }
        if (args is not null && args.TryGetValue("dryRun", out var dr) && dr.ValueKind == JsonValueKind.True)
        {
            LeadWithDryRunNote(name, result);
        }
        MarkSeen(result);
        TrackEdits(name, args, result, before);
        await AddFormerSymbolHintAsync(name, args, result, cancellationToken);
        if (adjusted is not null) LeadWithPositionNote(result, adjusted);
        if (autoLoaded is not null)
        {
            result.Content.Add(new TextContentBlock
            {
                Text = ToolJson.Ok(new { note = $"No solution was loaded, so {autoLoaded} was loaded automatically." })
            });
        }
        return result;
    };

    /// <summary>
    /// Rewrites a dry-run result so its first field says nothing was written and what to call next.
    /// Only touches a JSON object result that reports <c>dryRun: true</c> and was not applied; errors,
    /// refusals without that shape and non-JSON results are left alone.
    /// </summary>
    public static void LeadWithDryRunNote(string toolName, CallToolResult result)
    {
        if (result.IsError == true || result.Content.Count == 0 || result.Content[0] is not TextContentBlock block) return;

        JsonObject? original;
        try
        {
            original = JsonNode.Parse(block.Text) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }
        if (original is null || original.ContainsKey("error") ||
            original["dryRun"] is not JsonValue d || !d.TryGetValue<bool>(out var isDryRun) || !isDryRun ||
            (original["applied"] is JsonValue a && a.TryGetValue<bool>(out var applied) && applied))
        {
            return;
        }

        var wouldApply = original["wouldApply"] is JsonValue w && w.TryGetValue<bool>(out var wa) && wa;
        var note = wouldApply
            ? $"PREVIEW ONLY: nothing was written. To make this change, call {toolName} again with the same " +
              "arguments and dryRun: false. The change is not done until a call returns applied: true."
            : "PREVIEW ONLY: nothing was written, and the real call would not apply either; see message and " +
              "conflicts below.";

        var rewritten = new JsonObject { ["dryRunOnly"] = note };
        foreach (var (key, value) in original.ToList())
        {
            original.Remove(key);
            rewritten[key] = value;
        }
        block.Text = rewritten.ToJsonString();
    }

    private static readonly ConcurrentDictionary<string, byte> EditedFiles = new(StringComparer.Ordinal);

    /// <summary>Per edited file, the solutions as they were before each edit to it (oldest first).</summary>
    private static readonly ConcurrentDictionary<string, List<Solution>> PreEditSolutions = new(StringComparer.Ordinal);

    /// <summary>
    /// Records files changed by an applied write and says so at the top of its result; adds a stale-position
    /// hint to an error from a positional call into a file edited earlier. A load_solution call starts over.
    /// </summary>
    public static void TrackEdits(string toolName, IDictionary<string, JsonElement>? args, CallToolResult result,
        Solution? before = null)
    {
        if (toolName == "load_solution")
        {
            EditedFiles.Clear();
            PreEditSolutions.Clear();
            UnseenFiles.Clear();
            return;
        }
        if (result.IsError == true || result.Content.Count == 0 || result.Content[0] is not TextContentBlock block) return;

        JsonObject? original;
        try
        {
            original = JsonNode.Parse(block.Text) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }
        if (original is null) return;

        if (original["error"] is JsonValue err && err.TryGetValue<string>(out var message))
        {
            var file = args is not null && args.TryGetValue("filePath", out var fp) && fp.ValueKind == JsonValueKind.String
                ? Normalize(fp.GetString()!)
                : null;
            var positional = args is not null && args.TryGetValue("line", out var line) && line.ValueKind == JsonValueKind.Number;
            if (file is not null && positional && EditedFiles.ContainsKey(file))
            {
                original["error"] = message + $" Note: {Path.GetFileName(file)} was edited by an earlier call in this " +
                                    "session, so a line number taken from a result before that edit may now point at " +
                                    "something else. Get fresh positions (document_outline, find_unused_members) or " +
                                    "pass fullyQualifiedName.";
                block.Text = original.ToJsonString();
            }
            return;
        }

        if (original["applied"] is not JsonValue a || !a.TryGetValue<bool>(out var applied) || !applied ||
            original["changes"] is not JsonArray changes)
        {
            return;
        }
        var files = changes.OfType<JsonObject>()
            .Select(c => c["file"] is JsonValue f && f.TryGetValue<string>(out var path) ? path : null)
            .Where(path => !string.IsNullOrEmpty(path))
            .Select(path => Normalize(path!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0) return;
        foreach (var f in files)
        {
            EditedFiles[f] = 0;
            UnseenFiles[f] = 0;
            if (before is null) continue;
            var snapshots = PreEditSolutions.GetOrAdd(f, _ => []);
            lock (snapshots)
            {
                if (!snapshots.Contains(before)) snapshots.Add(before);
            }
        }

        var note = $"Edited: {string.Join(", ", files.Select(Path.GetFileName))}. Line and column numbers for " +
                   (files.Count == 1 ? "this file" : "these files") + " from earlier results are now out of date; " +
                   "for further edits get fresh positions (document_outline, find_unused_members) or pass fullyQualifiedName.";
        var rewritten = new JsonObject { ["positionsShifted"] = note };
        foreach (var (key, value) in original.ToList())
        {
            original.Remove(key);
            rewritten[key] = value;
        }
        block.Text = rewritten.ToJsonString();
    }

    /// <summary>Edited files no result has mentioned since their last edit: positions the model has for them are old.</summary>
    private static readonly ConcurrentDictionary<string, byte> UnseenFiles = new(StringComparer.Ordinal);

    /// <summary>
    /// Marks edited files that a result mentions by path as seen: the model may now hold fresh positions for them.
    /// Call before TrackEdits, which marks the files an applied edit changed as unseen again.
    /// </summary>
    public static void MarkSeen(CallToolResult result)
    {
        if (UnseenFiles.IsEmpty || ErrorMessage(result) is not null) return;
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        // A preview names the file but shows no fresh positions.
        if (text.Contains("\"dryRun\":true", StringComparison.Ordinal)) return;
        foreach (var file in UnseenFiles.Keys)
        {
            if (text.Contains(file, StringComparison.Ordinal) ||
                text.Contains(JsonEncodedText.Encode(file).ToString(), StringComparison.Ordinal))
            {
                UnseenFiles.TryRemove(file, out _);
            }
        }
    }

    /// <summary>
    /// Refuses a positional call that would act on the wrong declaration: its file was edited earlier in the session
    /// and no result has shown that file since, its line and column are exactly on declaration X's name now, and
    /// before the edit they were exactly on a different declaration Y's name. The model's position is from before
    /// the edit, so it meant Y. Returns the refusal naming both, with the fullyQualifiedName for each, or null.
    /// </summary>
    public static async Task<string?> CheckWrongTargetAsync(string toolName, IDictionary<string, JsonElement>? args,
        CancellationToken cancellationToken = default)
    {
        if (args is null || WorkspaceHost.LoadedPath is null) return null;
        if (!args.TryGetValue("filePath", out var fp) || fp.ValueKind != JsonValueKind.String) return null;
        if (!args.TryGetValue("line", out var ln) || !ln.TryGetInt32(out var line)) return null;
        if (!args.TryGetValue("column", out var cl) || !cl.TryGetInt32(out var column)) return null;
        var file = Normalize(fp.GetString()!);
        if (!UnseenFiles.ContainsKey(file) || !PreEditSolutions.TryGetValue(file, out var snapshots)) return null;

        var (now, nowExact) = await DeclarationAtAsync(WorkspaceHost.Current, file, line, column, cancellationToken);
        if (now is null || !nowExact) return null;

        List<Solution> solutions;
        lock (snapshots) solutions = [.. snapshots];
        var formerly = new List<ISymbol>();
        foreach (var solution in solutions)
        {
            var (symbol, exact) = await DeclarationAtAsync(solution, file, line, column, cancellationToken);
            if (symbol is null || !exact) continue;
            if (SameSymbol(symbol, now)) return null;  // the position was fresh for some state: let it through
            if (!formerly.Any(s => SameSymbol(s, symbol))) formerly.Add(symbol);
        }
        if (formerly.Count != 1) return null;

        var former = formerly[0];
        var formerName = MetadataName(former);
        var current = formerName is null ? null : await TryResolveAsync(formerName);
        var currentLine = current?.Locations.FirstOrDefault(l => l.IsInSource)?.GetLineSpan().StartLinePosition.Line;
        var nowName = MetadataName(now);
        var fileName = Path.GetFileName(file);
        var meant = current is null || currentLine is null
            ? $"If you meant '{former.ToDisplayString()}': it is no longer in the solution, so there is nothing to do."
            : $"If you meant '{former.ToDisplayString()}' (now at line {currentLine + 1}), call {toolName} with " +
              $"fullyQualifiedName: \"{formerName}\".";
        var other = nowName is null
            ? $"If you meant '{now.ToDisplayString()}', get fresh positions with document_outline first."
            : $"If you meant '{now.ToDisplayString()}', call {toolName} with fullyQualifiedName: \"{nowName}\".";
        return $"Refused, this call did nothing: line {line}, column {column} of {fileName} is now on {Kind(now)} " +
               $"'{now.ToDisplayString()}', but before an earlier edit in this session it was on {Kind(former)} " +
               $"'{former.ToDisplayString()}', and no result since that edit has shown {fileName}, so this position " +
               $"is probably out of date. {meant} {other}";
    }

    /// <summary>What a stale position pointed at before an earlier edit, and where that symbol is now.</summary>
    public sealed record FormerSymbol(ISymbol Former, string? Name, ISymbol? Current, LinePosition? Now,
        bool ExactName, bool DeclarationThereNow);

    /// <summary>
    /// For a positional call (filePath + line) into a file edited earlier in the session: the single declaration
    /// whose name was on that line before an edit (null when none or several match), whether the column pointed
    /// exactly at its name, and whether that symbol still exists.
    /// </summary>
    public static async Task<FormerSymbol?> FindFormerSymbolAsync(IDictionary<string, JsonElement>? args,
        CancellationToken cancellationToken = default)
    {
        if (args is null) return null;
        if (!args.TryGetValue("filePath", out var fp) || fp.ValueKind != JsonValueKind.String) return null;
        if (!args.TryGetValue("line", out var ln) || !ln.TryGetInt32(out var line)) return null;
        var column = args.TryGetValue("column", out var cl) && cl.TryGetInt32(out var c) ? c : 0;
        var file = Normalize(fp.GetString()!);
        if (!PreEditSolutions.TryGetValue(file, out var snapshots)) return null;

        List<Solution> solutions;
        lock (snapshots) solutions = [.. snapshots];
        var formerly = new List<(ISymbol Symbol, bool Exact)>();
        foreach (var solution in solutions)
        {
            var (symbol, exact) = await DeclarationAtAsync(solution, file, line, column, cancellationToken);
            if (symbol is null) continue;
            var i = formerly.FindIndex(f => SameSymbol(f.Symbol, symbol));
            if (i < 0) formerly.Add((symbol, exact));
            else if (exact) formerly[i] = (formerly[i].Symbol, true);
        }
        if (formerly.Count != 1) return null;

        var (former, exactName) = formerly[0];
        var name = MetadataName(former);
        var current = name is null ? null : await TryResolveAsync(name);
        var now = current?.Locations.FirstOrDefault(l => l.IsInSource)?.GetLineSpan().StartLinePosition;
        var (there, thereExact) = await DeclarationAtAsync(WorkspaceHost.Current, file, line, column, cancellationToken);
        return new FormerSymbol(former, name, now is null ? null : current, now, exactName, there is not null && thereExact);
    }

    /// <summary>
    /// When a positional call into an edited file failed, its line and column pointed exactly at a declaration's
    /// name before an edit, nothing is declared at that spot now, and the symbol still exists: runs the call again
    /// on that symbol by fullyQualifiedName (filePath/line/column removed from <paramref name="args"/>). Returns the
    /// retried result and a note saying what was done, or the original result (and arguments) unchanged.
    /// Found on the bench: Qwen3-8B, told exactly how to retry, moved on and reported the delete done.
    /// </summary>
    public static async Task<(CallToolResult Result, string? Note)> RetryAtFormerSymbolAsync(
        IDictionary<string, JsonElement> args, CallToolResult result,
        Func<CancellationToken, Task<CallToolResult>> call, CancellationToken cancellationToken = default)
    {
        if (ErrorMessage(result) is null) return (result, null);
        if (await FindFormerSymbolAsync(args, cancellationToken) is not
            { ExactName: true, DeclarationThereNow: false, Current: not null, Name: { } name, Now: { } now } former)
        {
            return (result, null);
        }

        var saved = new Dictionary<string, JsonElement>(args);
        var file = Path.GetFileName(args["filePath"].GetString()!);
        var line = args["line"].GetInt32();
        args.Remove("filePath");
        args.Remove("line");
        args.Remove("column");
        args["fullyQualifiedName"] = JsonSerializer.SerializeToElement(name);

        var retried = await call(cancellationToken);
        if (ErrorMessage(retried) is not null)
        {
            args.Clear();
            foreach (var (k, v) in saved) args[k] = v;
            return (result, null);
        }
        var display = former.Former.ToDisplayString();
        return (retried, $"Stale position adjusted: line {line} of {file} held {Kind(former.Former)} '{display}' before " +
                         $"an earlier edit in this session; it is now at line {now.Line + 1}. This call was run on " +
                         $"'{display}' (fullyQualifiedName: \"{name}\"), not on line {line}. For further calls get fresh " +
                         "positions (document_outline, find_unused_members) or pass fullyQualifiedName.");
    }

    /// <summary>Puts the position note first, or second after a dryRunOnly note.</summary>
    public static void LeadWithPositionNote(CallToolResult result, string note)
    {
        JsonObject? original = null;
        if (result.Content.Count > 0 && result.Content[0] is TextContentBlock block)
        {
            try { original = JsonNode.Parse(block.Text) as JsonObject; }
            catch (JsonException) { }
        }
        if (original is null)
        {
            result.Content.Add(new TextContentBlock { Text = ToolJson.Ok(new { positionAdjusted = note }) });
            return;
        }
        var rewritten = new JsonObject();
        if (original["dryRunOnly"] is { } dry)
        {
            original.Remove("dryRunOnly");
            rewritten["dryRunOnly"] = dry;
        }
        rewritten["positionAdjusted"] = note;
        foreach (var (key, value) in original.ToList())
        {
            original.Remove(key);
            rewritten[key] = value;
        }
        ((TextContentBlock)result.Content[0]).Text = rewritten.ToJsonString();
    }

    private static string? ErrorMessage(CallToolResult result)
    {
        if (result.Content.Count == 0 || result.Content[0] is not TextContentBlock block) return result.IsError == true ? "" : null;
        try
        {
            return JsonNode.Parse(block.Text) is JsonObject o && o["error"] is JsonValue e && e.TryGetValue<string>(out var m)
                ? m
                : result.IsError == true ? block.Text : null;
        }
        catch (JsonException)
        {
            return result.IsError == true ? block.Text : null;
        }
    }

    private static bool HasProperty(JsonElement schema, string name) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var props) &&
        props.ValueKind == JsonValueKind.Object && props.TryGetProperty(name, out _);

    /// <summary>
    /// For an error from a positional call into a file edited earlier in the session: names the declaration that
    /// was at that line before an edit, where it is now and the fullyQualifiedName to retry with (or that it has
    /// since been removed). Does nothing when no single declaration matches.
    /// </summary>
    public static async Task AddFormerSymbolHintAsync(string toolName, IDictionary<string, JsonElement>? args, CallToolResult result,
        CancellationToken cancellationToken = default)
    {
        if (result.Content.Count == 0 || result.Content[0] is not TextContentBlock block) return;
        JsonObject? original;
        try
        {
            original = JsonNode.Parse(block.Text) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }
        if (original?["error"] is not JsonValue err || !err.TryGetValue<string>(out var message)) return;
        if (await FindFormerSymbolAsync(args, cancellationToken) is not { } found) return;

        var (former, name) = (found.Former, found.Name);
        // Lead with what happened and the exact retry: models skimmed past a hint at the end of a long error
        // and reported the task done. The tool's own message follows, without the generic stale-line note.
        var file = Path.GetFileName(args!["filePath"].GetString()!);
        var line = args["line"].GetInt32();
        var detail = message.Split(" Note: ")[0];
        if (found.Current is null || found.Now is not { } pos)
        {
            original["error"] = $"Stale position: line {line} of {file} held {Kind(former)} '{former.ToDisplayString()}' " +
                                "before an earlier edit in this session" +
                                (name is null ? "; positions in this file have moved." : ", and it is no longer in the solution.") +
                                $" This call did nothing. (Tool said: {detail})";
        }
        else
        {
            original["error"] = $"Stale position, this call did nothing: line {line} of {file} held {Kind(former)} " +
                                $"'{former.ToDisplayString()}' before an earlier edit in this session; it is now at line " +
                                $"{pos.Line + 1}, column {pos.Character + 1} and is unchanged. Next step: call {toolName} again " +
                                $"with fullyQualifiedName: \"{name}\" (instead of filePath/line/column). (Tool said: {detail})";
        }
        block.Text = original.ToJsonString();
    }

    /// <summary>
    /// The innermost declaration whose name sits on the requested line (the positions models reuse come from results
    /// that point at a declaration's identifier), and whether the column falls on that name.
    /// </summary>
    private static async Task<(ISymbol? Symbol, bool ExactName)> DeclarationAtAsync(Solution solution, string file,
        int line, int column, CancellationToken cancellationToken)
    {
        var document = solution.GetDocumentIdsWithFilePath(file).Select(solution.GetDocument).FirstOrDefault(d => d is not null);
        if (document is null) return (null, false);
        var text = await document.GetTextAsync(cancellationToken);
        if (line < 1 || line > text.Lines.Count) return (null, false);
        var textLine = text.Lines[line - 1];
        var columnOnLine = column >= 1 && column - 1 <= textLine.Span.Length;
        var position = textLine.Start + Math.Clamp(column - 1, 0, textLine.Span.Length);
        var root = await document.GetSyntaxRootAsync(cancellationToken);
        var model = await document.GetSemanticModelAsync(cancellationToken);
        if (root is null || model is null) return (null, false);

        for (var node = root.FindToken(position).Parent; node is not null; node = node.Parent)
        {
            var symbol = model.GetDeclaredSymbol(node, cancellationToken);
            if (symbol is null || symbol is INamespaceSymbol) continue;
            var name = symbol.Locations.FirstOrDefault(l => l.IsInSource && l.SourceTree == node.SyntaxTree &&
                                                            l.GetLineSpan().StartLinePosition.Line == line - 1);
            if (name is not null)
            {
                return (symbol, columnOnLine && name.SourceSpan.Start <= position && position <= name.SourceSpan.End);
            }
        }
        return (null, false);
    }

    private static async Task<ISymbol?> TryResolveAsync(string fullyQualifiedName)
    {
        try
        {
            return await RefactorTools.ResolveByFullyQualifiedNameAsync(WorkspaceHost.Current, fullyQualifiedName);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool SameSymbol(ISymbol a, ISymbol b) =>
        MetadataName(a) == MetadataName(b) && a.ToDisplayString() == b.ToDisplayString();

    private static string Kind(ISymbol symbol) => symbol switch
    {
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        INamedTypeSymbol t => t.TypeKind.ToString().ToLowerInvariant(),
        _ => symbol.Kind.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// The name ResolveByFullyQualifiedNameAsync accepts: 'Ns.Type', 'Ns.Outer+Inner.Member', and a parameter list
    /// for an overloaded method. Null for constructors and other members that can't be named that way.
    /// </summary>
    public static string? MetadataName(ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol type) return TypeMetadataName(type);
        if (symbol.ContainingType is null || symbol is IMethodSymbol { MethodKind: not MethodKind.Ordinary }) return null;
        var name = TypeMetadataName(symbol.ContainingType) + "." + symbol.Name;
        if (symbol is IMethodSymbol method && symbol.ContainingType.GetMembers(symbol.Name).Length > 1)
        {
            name += "(" + string.Join(", ", method.Parameters.Select(p => p.Type.ToDisplayString())) + ")";
        }
        return name;
    }

    private static string TypeMetadataName(INamedTypeSymbol type) =>
        type.ContainingType is not null
            ? TypeMetadataName(type.ContainingType) + "+" + type.MetadataName
            : type.ContainingNamespace is { IsGlobalNamespace: false } ns
                ? ns.ToDisplayString() + "." + type.MetadataName
                : type.MetadataName;

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static CallToolResult ErrorResult(string message) => new()
    {
        // Same shape as every other tool error (ToolJson.Error): a JSON {"error": ...} text result.
        Content = [new TextContentBlock { Text = ToolJson.Error(message) }],
        IsError = true
    };

    /// <summary>
    /// Converts argument values in place to the JSON types the tool's input schema declares, where
    /// the conversion is unambiguous. Returns one message per argument that has the wrong type and
    /// can't be converted. Unknown arguments and values that already match are left alone.
    /// </summary>
    public static List<string> CoerceArguments(JsonElement schema, IDictionary<string, JsonElement> args)
    {
        var problems = new List<string>();
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
        {
            return problems;
        }

        foreach (var key in args.Keys.ToList())
        {
            if (!props.TryGetProperty(key, out var propSchema)) continue;
            var types = DeclaredTypes(propSchema);
            if (types.Count == 0) continue;

            var value = args[key];
            if (Matches(value, types)) continue;

            if (TryConvert(value, types, out var converted))
            {
                args[key] = converted;
            }
            else
            {
                var raw = value.GetRawText();
                if (raw.Length > 60) raw = raw[..60] + "...";
                problems.Add($"'{key}' expects {string.Join(" or ", types.Where(t => t != "null"))}, got {Describe(value.ValueKind)} {raw}");
            }
        }
        return problems;
    }

    private static List<string> DeclaredTypes(JsonElement propSchema)
    {
        if (!propSchema.TryGetProperty("type", out var t)) return [];
        return t.ValueKind switch
        {
            JsonValueKind.String => [t.GetString()!],
            JsonValueKind.Array => t.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!).ToList(),
            _ => []
        };
    }

    private static bool Matches(JsonElement v, List<string> types) => v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => true, // optional parameters; the tool decides
        JsonValueKind.String => types.Contains("string"),
        JsonValueKind.True or JsonValueKind.False => types.Contains("boolean"),
        JsonValueKind.Number => types.Contains("number") ||
                                (types.Contains("integer") && v.TryGetInt64(out _)),
        JsonValueKind.Array => types.Contains("array"),
        JsonValueKind.Object => types.Contains("object"),
        _ => false
    };

    private static bool TryConvert(JsonElement v, List<string> types, out JsonElement converted)
    {
        converted = default;
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString()!.Trim();
            if (types.Contains("boolean") && bool.TryParse(s, out var b))
            {
                converted = JsonSerializer.SerializeToElement(b);
                return true;
            }
            if (types.Contains("integer") && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
            {
                converted = JsonSerializer.SerializeToElement(l);
                return true;
            }
            if (types.Contains("number") && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                converted = JsonSerializer.SerializeToElement(d);
                return true;
            }
            if ((types.Contains("array") && s.StartsWith('[')) || (types.Contains("object") && s.StartsWith('{')))
            {
                try
                {
                    using var doc = JsonDocument.Parse(s);
                    var kind = doc.RootElement.ValueKind;
                    if ((kind == JsonValueKind.Array && types.Contains("array")) ||
                        (kind == JsonValueKind.Object && types.Contains("object")))
                    {
                        converted = doc.RootElement.Clone();
                        return true;
                    }
                }
                catch (JsonException)
                {
                    // fall through: reported as a problem
                }
            }
            return false;
        }

        // A whole number sent as 12.0 for an integer parameter.
        if (v.ValueKind == JsonValueKind.Number && types.Contains("integer") &&
            v.TryGetDouble(out var dbl) && dbl == Math.Floor(dbl) && Math.Abs(dbl) < long.MaxValue)
        {
            converted = JsonSerializer.SerializeToElement((long)dbl);
            return true;
        }

        // A scalar where a string is wanted (newName: 123, interfaceName: true).
        if (types.Contains("string") && v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
        {
            converted = JsonSerializer.SerializeToElement(v.GetRawText());
            return true;
        }
        return false;
    }

    private static string Describe(JsonValueKind k) => k switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        _ => k.ToString().ToLowerInvariant()
    };

    /// <summary>
    /// Solutions a call could plausibly mean. From a filePath: walk up from its directory and return
    /// the .sln/.slnx files in the nearest directory that has any. Otherwise the working directory's
    /// .sln/.slnx files, or, if there are none, its single .csproj.
    /// </summary>
    public static IReadOnlyList<string> FindSolutionCandidates(string? filePath, string workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            try
            {
                var full = Path.GetFullPath(filePath);
                var dir = File.Exists(full) || Path.HasExtension(full) ? Path.GetDirectoryName(full) : full;
                for (var d = dir is null ? null : new DirectoryInfo(dir); d is not null; d = d.Parent)
                {
                    if (!d.Exists) continue;
                    var found = Solutions(d.FullName);
                    if (found.Count > 0) return found;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // malformed path: fall back to the working directory
            }
        }

        if (!Directory.Exists(workingDirectory)) return [];
        var here = Solutions(workingDirectory);
        if (here.Count > 0) return here;
        var projects = Directory.GetFiles(workingDirectory, "*.csproj");
        return projects.Length == 1 ? projects : [];
    }

    private static List<string> Solutions(string dir) =>
        Directory.EnumerateFiles(dir)
            .Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
}
