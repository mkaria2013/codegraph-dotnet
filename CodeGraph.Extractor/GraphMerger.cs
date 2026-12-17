using System.Text.RegularExpressions;
using CodeGraph.Shared;
using Microsoft.Extensions.Logging;

namespace CodeGraph.Extractor;

/// <summary>
/// The result of a merge: the Roslyn graph plus the web, script and database graphs.
/// </summary>
internal sealed record MergedGraph
(
    List<CodeNode> Nodes,
    List<CodeEdge> Edges,
    bool DbImported,
    IReadOnlyList<string> Failures
);

/// <summary>
/// Merges the Roslyn graph with the web linkers, the JavaScript extractor and the optional database graph.
/// This class never opens a SQL connection.
/// </summary>
internal static class GraphMerger
{
    private static readonly Regex ProjectReference = new
    (
        "\"(?<path>[^\"]+?\\.(?:cs|vb|fs)proj)\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git", "packages"];

    public static MergedGraph Merge(CodeGraphOptions options, ExtractionResult extraction, ILogger logger)
    {
        string solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(options.SolutionPath)) ?? string.Empty;
        List<CodeNode> nodes = extraction.Nodes.ToList();
        List<CodeEdge> edges = extraction.Edges.ToList();

        foreach (string webRoot in FindWebRoots(options.SolutionPath))
        {
            logger.LogInformation("Linking web files in {WebRoot}", webRoot);
            if (Directory.Exists(Path.Combine(webRoot, "Views")))
            {
                (IReadOnlyList<CodeNode> linkedViews, IReadOnlyList<CodeEdge> linkedEdges) =
                    WebGraphLinker.Link(webRoot, extraction.Nodes, extraction.WebHints);
                nodes.AddRange(linkedViews);
                edges.AddRange(linkedEdges);
            }

            (IReadOnlyList<CodeNode> allViews, IReadOnlyList<CodeEdge> viewEdges) =
                WebGraphLinker.ExtractAllViews(webRoot);
            (IReadOnlyList<CodeNode> jsNodes, IReadOnlyList<CodeEdge> jsEdges) =
                JsFunctionExtractor.Extract(webRoot);
            nodes.AddRange(allViews);
            nodes.AddRange(jsNodes);
            edges.AddRange(viewEdges);
            edges.AddRange(jsEdges);
        }

        WebFormsLinkResult forms = WebFormsGraphLinker.Extract(solutionDirectory, extraction.Nodes);
        if (forms.Nodes.Count > 0)
        {
            nodes = nodes
                .Select
                (
                    node => forms.RoutePaths.TryGetValue(node.MethodId, out string? routePath)
                        ? node with { RoutePath = routePath }
                        : node
                )
                .Concat(forms.Nodes)
                .ToList();
            edges.AddRange(forms.Edges);
        }

        nodes = Dedupe(nodes);
        edges = edges.Distinct().ToList();

        bool dbImported = false;
        if (options.EnableDbGraph)
        {
            if (!DbGraph.TryLoad(options.DbGraphPath, out DbGraphFile? file, out string? error) || file is null)
            {
                logger.LogWarning("Database graph import skipped: {Error}", error);
            }
            else
            {
                HashSet<string> called = edges
                    .Where(edge => edge.EdgeType == "executes")
                    .Select(edge => edge.CalleeId)
                    .ToHashSet(StringComparer.Ordinal);
                DbGraphSelection selection = DbGraph.SelectForCode(file, called);
                nodes = Dedupe(nodes.Concat(selection.Nodes));
                edges = edges.Concat(selection.Edges).Distinct().ToList();
                dbImported = true;
                if (selection.MissingProcedures.Count > 0)
                {
                    logger.LogWarning
                    (
                        "Procedure constants with no database match: {Names}",
                        string.Join(", ", selection.MissingProcedures)
                    );
                }

                logger.LogInformation
                (
                    "{Count} exported procedures are not called by code",
                    selection.UnusedProcedures
                );
            }
        }

        HashSet<string> ids = nodes.Select(node => node.MethodId).ToHashSet(StringComparer.Ordinal);
        edges = edges.Where(edge => ids.Contains(edge.CallerId) && ids.Contains(edge.CalleeId)).ToList();
        return new MergedGraph(nodes, edges, dbImported, extraction.Failures);
    }

    /// <summary>
    /// Returns project folders that hold views, pages or static web files.
    /// </summary>
    internal static IReadOnlyList<string> FindWebRoots(string solutionPath)
    {
        string solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(solutionPath)) ?? string.Empty;
        List<string> projectDirectories = [];
        if (File.Exists(solutionPath))
        {
            foreach (Match match in ProjectReference.Matches(File.ReadAllText(solutionPath)))
            {
                string relative = match.Groups["path"].Value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                string? directory = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(solutionDirectory, relative)));
                if (directory is not null && Directory.Exists(directory))
                {
                    projectDirectories.Add(directory);
                }
            }
        }

        if (projectDirectories.Count == 0 && Directory.Exists(solutionDirectory))
        {
            projectDirectories.AddRange
            (
                Directory.EnumerateFiles(solutionDirectory, "*.csproj", SearchOption.AllDirectories)
                    .Where(path => !SkippedFolders.Any(folder => path.Contains($"{Path.DirectorySeparatorChar}{folder}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)))
                    .Select(path => Path.GetDirectoryName(path)!)
            );
        }

        return projectDirectories
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where
            (
                directory => Directory.Exists(Path.Combine(directory, "Views"))
                    || Directory.Exists(Path.Combine(directory, "Pages"))
                    || Directory.Exists(Path.Combine(directory, "wwwroot"))
            )
            .ToList();
    }

    private static List<CodeNode> Dedupe(IEnumerable<CodeNode> nodes) =>
        nodes
            .GroupBy(node => node.MethodId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
}
