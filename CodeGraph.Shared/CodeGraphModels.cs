namespace CodeGraph.Shared;

/// <summary>
/// Configuration shared by the extractor and MCP server.
/// </summary>
public sealed class CodeGraphOptions
{
    public const string SectionName = "CodeGraph";

    public string ConnectionString { get; set; } = string.Empty;

    public string SolutionPath { get; set; } = string.Empty;

    public string ChangelogDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Product family. Several sources (solutions) can share one product.
    /// </summary>
    public string ProductId { get; set; } = "default";

    /// <summary>
    /// Solution or service that was indexed. The extractor always writes this source.
    /// </summary>
    public string SourceId { get; set; } = "main";

    /// <summary>
    /// When true, MCP reads every source stored for <see cref="ProductId"/>.
    /// The extractor still writes one <see cref="SourceId"/>.
    /// </summary>
    public bool ReadByProduct { get; set; }

    /// <summary>
    /// Base64-encoded 32-byte key. Read from CodeGraph:EncryptionKey or the env var CODEGRAPH_ENCRYPTION_KEY. Never stored in the repo.
    /// </summary>
    public string EncryptionKey { get; set; } = string.Empty;

    /// <summary>
    /// When false, extraction ignores stored procedures and the database export.
    /// Existing code-only results stay the same.
    /// </summary>
    public bool EnableDbGraph { get; set; }

    /// <summary>
    /// Path to codegraph_db.json written by the database scanner.
    /// </summary>
    public string DbGraphPath { get; set; } = string.Empty;
}

/// <summary>
/// A user-declared code member stored in the graph.
/// </summary>
public sealed record CodeNode
(
    string MethodId,
    string Name,
    string ClassName,
    string Namespace,
    string Layer,
    string FilePath,
    int? LineStart,
    int? LineEnd,
    string? Summary,
    string BodyHash,
    DateTime LastSeen,
    bool Active,
    string? MemberKind = "Method",
    string? RoutePath = null,
    string ProductId = "",
    string SourceId = "",
    string? Role = null
);

/// <summary>
/// Human-readable node fields stored only inside the encrypted payload.
/// </summary>
public sealed record NodePayload
(
    string MethodId,
    string Name,
    string ClassName,
    string Namespace,
    string Layer,
    string FilePath,
    int? LineStart,
    int? LineEnd,
    string? Summary,
    string BodyHash,
    string? MemberKind,
    string? RoutePath,
    string? Role
)
{
    /// <summary>
    /// Copies the readable fields from a graph node.
    /// </summary>
    public static NodePayload From(CodeNode node)
    {
        return new NodePayload
        (
            node.MethodId,
            node.Name,
            node.ClassName,
            node.Namespace,
            node.Layer,
            node.FilePath,
            node.LineStart,
            node.LineEnd,
            node.Summary,
            node.BodyHash,
            node.MemberKind,
            node.RoutePath,
            node.Role
        );
    }

    /// <summary>
    /// Rebuilds a graph node using operational columns that stay outside the payload.
    /// </summary>
    public CodeNode ToNode(DateTime lastSeen, bool active, string productId, string sourceId)
    {
        return new CodeNode
        (
            MethodId,
            Name,
            ClassName,
            Namespace,
            Layer,
            FilePath,
            LineStart,
            LineEnd,
            Summary,
            BodyHash,
            lastSeen,
            active,
            MemberKind,
            RoutePath,
            productId,
            sourceId,
            Role
        );
    }
}

/// <summary>
/// A directed relationship between two code members.
/// </summary>
public sealed record CodeEdge
(
    string CallerId,
    string CalleeId,
    string EdgeType,
    string ProductId = "",
    string SourceId = ""
);

/// <summary>
/// A graph node returned with its traversal depth.
/// </summary>
public sealed record GraphNodeResult
(
    string MethodId,
    string Name,
    string ClassName,
    string Namespace,
    string Layer,
    string FilePath,
    int? LineStart,
    int Depth,
    string EdgeType
);

/// <summary>
/// Detailed node data and direct relationships.
/// </summary>
public sealed record MethodDetailResult
(
    CodeNode Node,
    IReadOnlyList<CodeNode> Callers,
    IReadOnlyList<CodeNode> Callees
);
