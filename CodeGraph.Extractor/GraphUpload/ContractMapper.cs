using CodeGraph.Shared;

namespace CodeGraph.Extractor.Publish;

/// <summary>
/// Maps CodeNode and CodeEdge to the contract v2 shapes.
/// </summary>
public static class ContractMapper
{
    /// <summary>
    /// Makes a path relative to the solution folder, with forward slashes.
    /// A path that is empty (database nodes) stays empty.
    /// </summary>
    public static string RelativePath(string solutionDirectory, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return string.Empty;
        }

        string path = filePath;
        if (Path.IsPathRooted(path))
        {
            path = Path.GetRelativePath(solutionDirectory, path);
        }

        return path.Replace('\\', '/');
    }

    public static string MapLayer(string layer) => layer switch
    {
        "StoredProcedure" => "Procedure",
        "" => "Other",
        _ => layer
    };

    public static GraphNodeDto Map(CodeNode node, string solutionDirectory)
    {
        string kind = node.MemberKind switch
        {
            null or "" => "Method",
            "StoredProcedure" => "Procedure",
            var value => value
        };
        return new GraphNodeDto
        (
            node.MethodId,
            node.Name,
            node.ClassName,
            node.Namespace,
            MapLayer(node.Layer),
            kind,
            RelativePath(solutionDirectory, node.FilePath),
            node.LineStart,
            node.LineEnd,
            string.IsNullOrWhiteSpace(node.RoutePath) ? null : node.RoutePath,
            string.IsNullOrWhiteSpace(node.Role) ? null : node.Role,
            string.IsNullOrWhiteSpace(node.Summary) ? null : node.Summary,
            node.BodyHash
        );
    }

    public static GraphEdgeDto Map(CodeEdge edge) => new(edge.CallerId, edge.CalleeId, edge.EdgeType);
}
