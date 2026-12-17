using System.ComponentModel;
using CodeGraph.Shared;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace CodeGraph.McpServer;

internal sealed record ToolResult<T>(bool Success, T? Data, string? Error)
{
    public static ToolResult<T> Ok(T data) => new(true, data, null);

    public static ToolResult<T> Fail(string error) => new(false, default, error);
}

[McpServerToolType]
internal sealed class CodeGraphTools
(
    CodeGraphRepository repository,
    IOptions<CodeGraphOptions> options
)
{
    private readonly CodeGraphRepository _repository = repository;
    private readonly CodeGraphOptions _options = options.Value;

    [McpServerTool(Name = "find_method")]
    [Description("Find active members in the configured product or source by name, class, or partial signature. Each hit includes sourceId. Returns at most 50 targeted matches.")]
    public async Task<ToolResult<object>> FindMethodAsync
    (
        [Description("Member name, type name, class name, or partial fully-qualified signature.")]
        string name_or_partial
    )
    {
        if (string.IsNullOrWhiteSpace(name_or_partial))
        {
            return ToolResult<object>.Fail("name_or_partial is required.");
        }

        IReadOnlyList<CodeNode> nodes = await _repository.FindMethodsAsync(name_or_partial.Trim());
        object data = nodes.Select
        (
            node => new
            {
                node.MethodId,
                node.SourceId,
                node.Layer,
                node.MemberKind,
                node.RoutePath,
                node.FilePath,
                node.LineStart
            }
        );
        return ToolResult<object>.Ok(data);
    }

    [McpServerTool(Name = "get_callers")]
    [Description("Get recursive active caller chains for an exact method_id. Depth is capped at 5 and output at 100 nodes.")]
    public Task<ToolResult<object>> GetCallersAsync
    (
        [Description("Exact MethodId returned by find_method.")] string method_id,
        [Description("Traversal depth from 1 through 5.")] int depth = 1,
        [Description("Source id from find_method. Required when the same method id exists in more than one source.")]
        string? source_id = null
    ) => TraverseAsync(method_id, depth, callers: true, source_id);

    [McpServerTool(Name = "get_callees")]
    [Description("Get recursive active callee chains for an exact method_id, resolving interface calls to implementations.")]
    public Task<ToolResult<object>> GetCalleesAsync
    (
        [Description("Exact MethodId returned by find_method.")] string method_id,
        [Description("Traversal depth from 1 through 5.")] int depth = 1,
        [Description("Source id from find_method. Required when the same method id exists in more than one source.")]
        string? source_id = null
    ) => TraverseAsync(method_id, depth, callers: false, source_id);

    [McpServerTool(Name = "get_layer_map")]
    [Description("Get active members for one exact layer, grouped by class. Results are capped at 200 members.")]
    public async Task<ToolResult<object>> GetLayerMapAsync
    (
        [Description("Controller, Api, Service, Manager, Repository, Model, Test, Page, View, Script, Route, StoredProcedure, Table, or Other.")]
        string layer
    )
    {
        if (string.IsNullOrWhiteSpace(layer))
        {
            return ToolResult<object>.Fail("layer is required.");
        }

        string[] knownLayers =
        [
            "Controller", "Api", "Service", "Manager", "Repository", "Model", "Test", "Page",
            "View", "Script", "Route", "StoredProcedure", "Table", "Other"
        ];
        string trimmed = layer.Trim();
        string normalized = knownLayers.FirstOrDefault(value => value.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            ?? trimmed;

        IReadOnlyList<CodeNode> nodes = await _repository.GetLayerAsync(normalized);
        object data = nodes
            .GroupBy(node => new { node.Namespace, node.ClassName })
            .Select
            (
                group => new
                {
                    group.Key.Namespace,
                    group.Key.ClassName,
                    Members = group.Select
                    (
                        node => new
                        {
                            node.MethodId,
                            node.SourceId,
                            node.MemberKind,
                            node.Name,
                            node.FilePath,
                            node.LineStart
                        }
                    )
                }
            );
        return ToolResult<object>.Ok(data);
    }

    [McpServerTool(Name = "get_feature_stack")]
    [Description("Find a feature across Web/API layers (Script, Route, View, Controller, Service, Manager, Repository). Returns at most 80 location hits, grouped by layer.")]
    public async Task<ToolResult<object>> GetFeatureStackAsync
    (
        [Description("Feature or page name, such as EnrollmentSummary or Payroll.")]
        string name_or_partial
    )
    {
        if (string.IsNullOrWhiteSpace(name_or_partial))
        {
            return ToolResult<object>.Fail("name_or_partial is required.");
        }

        IReadOnlyList<CodeNode> nodes = await _repository.GetFeatureStackAsync(name_or_partial.Trim());
        object data = nodes
            .GroupBy(node => node.Layer)
            .Select
            (
                group => new
                {
                    Layer = group.Key,
                    Members = group.Select
                    (
                        node => new
                        {
                            node.MethodId,
                            node.SourceId,
                            node.MemberKind,
                            node.RoutePath,
                            node.ClassName,
                            node.Name,
                            node.FilePath,
                            node.LineStart
                        }
                    )
                }
            );
        return ToolResult<object>.Ok(data);
    }

    [McpServerTool(Name = "get_method_detail")]
    [Description("Get the full node record and direct active callers and callees for an exact method_id.")]
    public async Task<ToolResult<object>> GetMethodDetailAsync
    (
        [Description("Exact MethodId returned by find_method.")] string method_id,
        [Description("Source id from find_method. Required when the same method id exists in more than one source.")]
        string? source_id = null
    )
    {
        (CodeNode? node, string? error) = await ResolveMethodAsync(method_id, source_id);
        if (node is null)
        {
            return ToolResult<object>.Fail(error ?? $"Active method_id was not found: {method_id}");
        }

        IReadOnlyList<GraphNodeResult> callers = await _repository.TraverseAsync
        (
            method_id,
            depth: 1,
            callers: true,
            sourceId: node.SourceId
        );
        IReadOnlyList<GraphNodeResult> callees = await _repository.TraverseAsync
        (
            method_id,
            depth: 1,
            callers: false,
            sourceId: node.SourceId
        );
        return ToolResult<object>.Ok(new { Node = node, Callers = callers, Callees = callees });
    }

    [McpServerTool(Name = "diff_since")]
    [Description("Return the parsed CodeGraph changelog sections for an exact yyyy-MM-dd date.")]
    public async Task<ToolResult<object>> DiffSinceAsync
    (
        [Description("Changelog date in yyyy-MM-dd format.")] string date
    )
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out DateOnly parsed))
        {
            return ToolResult<object>.Fail("date must use yyyy-MM-dd format.");
        }

        string path = Path.Combine(_options.ChangelogDirectory, $"{parsed:yyyy-MM-dd}.md");
        if (!File.Exists(path))
        {
            return ToolResult<object>.Fail($"No changelog exists for {parsed:yyyy-MM-dd}.");
        }

        string[] lines = await File.ReadAllLinesAsync(path);
        Dictionary<string, List<string>> sections = new(StringComparer.OrdinalIgnoreCase);
        string? currentSection = null;
        foreach (string line in lines)
        {
            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                currentSection = line[4..];
                sections[currentSection] = [];
            }
            else if (currentSection is not null && line.StartsWith("- ", StringComparison.Ordinal))
            {
                sections[currentSection].Add(line[2..]);
            }
        }

        return ToolResult<object>.Ok(new { Date = parsed.ToString("yyyy-MM-dd"), Sections = sections });
    }

    [McpServerTool(Name = "get_db_footprint")]
    [Description("Walk from a method (or an interface member, through its implementations) to the stored procedures it executes, the tables those procedures read, and the joins between those tables. Output is capped at 100 nodes.")]
    public async Task<ToolResult<object>> GetDbFootprintAsync
    (
        [Description("Exact MethodId returned by find_method.")] string method_id,
        [Description("Traversal depth from 1 through 5.")] int depth = 5,
        [Description("Source id from find_method. Required when the same method id exists in more than one source.")]
        string? source_id = null
    )
    {
        (bool imported, string? generatedAt, string? warning) = DbGraph.Status(_options.EnableDbGraph, _options.DbGraphPath);
        if (!imported)
        {
            return ToolResult<object>.Ok(new { imported = false, message = "database graph not imported" });
        }

        if (string.IsNullOrWhiteSpace(method_id))
        {
            return ToolResult<object>.Fail("method_id is required.");
        }

        if (depth is < 1 or > 5)
        {
            return ToolResult<object>.Fail("depth must be between 1 and 5.");
        }

        CodeNode? root = await _repository.GetMethodAsync(method_id, source_id);
        if (root is null)
        {
            return ToolResult<object>.Fail($"Method was not found: {method_id}");
        }

        List<GraphNodeResult> graph = (await _repository.TraverseAsync
        (
            method_id,
            depth,
            callers: false,
            sourceId: source_id
        )).ToList();
        IEnumerable<GraphNodeResult> implementations = (await _repository.TraverseAsync
        (
            method_id,
            1,
            callers: true,
            sourceId: source_id
        )).Where(node => node.EdgeType == "implements");
        foreach (GraphNodeResult implementation in implementations)
        {
            graph.Add(implementation);
            if (depth > 1)
            {
                graph.AddRange
                (
                    (await _repository.TraverseAsync(implementation.MethodId, depth - 1, callers: false, sourceId: root.SourceId))
                        .Select(node => node with { Depth = node.Depth + 1 })
                );
            }
        }

        graph = graph
            .GroupBy(node => node.MethodId, StringComparer.Ordinal)
            .Select(group => group.OrderBy(node => node.Depth).First())
            .ToList();
        List<GraphNodeResult> procedures = graph.Where(node => node.Layer == "StoredProcedure").ToList();
        Dictionary<string, (List<string> Reads, List<string> Writes)> tablesByProcedure = new(StringComparer.Ordinal);
        foreach (GraphNodeResult procedure in procedures)
        {
            IReadOnlyList<GraphNodeResult> tableEdges = await _repository.GetDirectNeighborsAsync(procedure.MethodId, root.SourceId, callers: false);
            tablesByProcedure[procedure.Name] =
            (
                tableEdges.Where(edge => edge.EdgeType == "reads").Select(edge => edge.Name).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                tableEdges.Where(edge => edge.EdgeType == "writes").Select(edge => edge.Name).Order(StringComparer.OrdinalIgnoreCase).ToList()
            );
        }

        return ToolResult<object>.Ok
        (
            new
            {
                imported = true,
                generated_at = generatedAt,
                warning,
                method = root.MethodId,
                procedures = tablesByProcedure
                    .Select(pair => new { procedure = pair.Key, reads = pair.Value.Reads, writes = pair.Value.Writes })
                    .ToList(),
                tables_read = tablesByProcedure.Values.SelectMany(pair => pair.Reads).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                tables_written = tablesByProcedure.Values.SelectMany(pair => pair.Writes).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                path = graph
                    .Where(node => node.Layer is not ("StoredProcedure" or "Table"))
                    .Select(node => new { node.MethodId, node.Layer, node.Depth, node.EdgeType })
                    .Take(100)
                    .ToList()
            }
        );
    }

    [McpServerTool(Name = "get_table_usage")]
    [Description("List every code-called procedure that reads or writes a table (case-insensitive name), the table's top joins, and the repositories, managers, and controllers above those procedures (code list capped at 100).")]
    public async Task<ToolResult<object>> GetTableUsageAsync
    (
        [Description("Table name, such as Contractor_Package.")] string table,
        [Description("Traversal depth from 1 through 5.")] int depth = 5
    )
    {
        (bool imported, string? generatedAt, string? warning) = DbGraph.Status(_options.EnableDbGraph, _options.DbGraphPath);
        if (!imported)
        {
            return ToolResult<object>.Ok(new { imported = false, message = "database graph not imported" });
        }

        if (string.IsNullOrWhiteSpace(table))
        {
            return ToolResult<object>.Fail("table is required.");
        }

        if (depth is < 1 or > 5)
        {
            return ToolResult<object>.Fail("depth must be between 1 and 5.");
        }

        string name = table.StartsWith("db:table:", StringComparison.OrdinalIgnoreCase)
            ? table["db:table:".Length..]
            : table;
        string? catalogName = DbGraph.FindTable(_options.DbGraphPath, name);
        string methodId = DbGraph.TableId(catalogName ?? name);
        CodeNode? node = await _repository.GetMethodAsync(methodId);
        if (node is null || !node.Active)
        {
            return ToolResult<object>.Ok
            (
                new
                {
                    imported = true,
                    generated_at = generatedAt,
                    warning,
                    message = catalogName is null
                        ? $"Table is not in the database export: {table}"
                        : node is not null
                            ? $"Table {catalogName} is inactive: the last CodeGraph index ran without the database graph, or no code-called procedure uses it anymore."
                            : $"Table {catalogName} exists, but no procedure called by code reads or writes it.",
                    nodes = Array.Empty<GraphNodeResult>()
                }
            );
        }

        IReadOnlyList<GraphNodeResult> tableEdges = await _repository.GetDirectNeighborsAsync(methodId, node.SourceId, callers: true);
        List<string> readers = tableEdges
            .Where(edge => edge.EdgeType == "reads")
            .Select(edge => edge.Name)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        List<string> writers = tableEdges
            .Where(edge => edge.EdgeType == "writes")
            .Select(edge => edge.Name)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        List<GraphNodeResult> procedures = tableEdges
            .Where(edge => edge.Layer == "StoredProcedure")
            .GroupBy(edge => edge.MethodId, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(edge => edge.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Dictionary<string, (string Layer, int Depth, string Procedure)> code = new(StringComparer.Ordinal);
        if (depth > 1)
        {
            foreach (GraphNodeResult procedure in procedures)
            {
                if (code.Count >= 100)
                {
                    break;
                }

                foreach (GraphNodeResult caller in await _repository.TraverseAsync(procedure.MethodId, depth - 1, callers: true, limit: 25))
                {
                    code.TryAdd(caller.MethodId, (caller.Layer, caller.Depth + 1, procedure.Name));
                }
            }
        }

        return ToolResult<object>.Ok
        (
            new
            {
                imported = true,
                generated_at = generatedAt,
                warning,
                table = node.Name,
                summary = node.Summary,
                procedure_count = procedures.Count,
                read_by = readers,
                written_by = writers,
                code = code
                    .OrderBy(pair => pair.Value.Depth)
                    .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                    .Take(100)
                    .Select(pair => new { methodId = pair.Key, layer = pair.Value.Layer, depth = pair.Value.Depth, via = pair.Value.Procedure })
                    .ToList()
            }
        );
    }

    private async Task<ToolResult<object>> TraverseAsync
    (
        string methodId,
        int depth,
        bool callers,
        string? sourceId
    )
    {
        (CodeNode? node, string? error) = await ResolveMethodAsync(methodId, sourceId);
        if (node is null)
        {
            return ToolResult<object>.Fail(error ?? $"Active method_id was not found: {methodId}");
        }

        if (depth is < 1 or > 5)
        {
            return ToolResult<object>.Fail("depth must be between 1 and 5.");
        }

        IReadOnlyList<GraphNodeResult> graph = await _repository.TraverseAsync
        (
            methodId,
            depth,
            callers,
            sourceId: node.SourceId
        );
        return ToolResult<object>.Ok(new { Root = node.MethodId, SourceId = node.SourceId, Nodes = graph });
    }

    private async Task<(CodeNode? Node, string? Error)> ResolveMethodAsync(string methodId, string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(methodId))
        {
            return (null, "method_id is required.");
        }

        try
        {
            CodeNode? node = await _repository.GetMethodAsync
            (
                methodId,
                string.IsNullOrWhiteSpace(sourceId) ? null : sourceId
            );
            if (node is null)
            {
                return (null, $"Active method_id was not found: {methodId}");
            }

            return (node, null);
        }
        catch (InvalidOperationException exception)
        {
            return (null, exception.Message);
        }
    }
}
