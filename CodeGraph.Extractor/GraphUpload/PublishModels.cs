using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeGraph.Extractor.Publish;

/// <summary>Contract v2 GraphNode.</summary>
public sealed record GraphNodeDto
(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("cls")] string Cls,
    [property: JsonPropertyName("ns")] string Ns,
    [property: JsonPropertyName("layer")] string Layer,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("line")] int? Line,
    [property: JsonPropertyName("lineEnd")] int? LineEnd,
    [property: JsonPropertyName("route")] string? Route,
    [property: JsonPropertyName("role")] string? Role,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("hash")] string Hash
);

/// <summary>Contract v2 GraphEdge.</summary>
public sealed record GraphEdgeDto
(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("type")] string Type
);

/// <summary>Contract v2 GraphCommit.</summary>
public sealed record GraphCommitDto
(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("date")] string Date,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("issueKeys")] IReadOnlyList<string> IssueKeys,
    [property: JsonPropertyName("files")] IReadOnlyList<string> Files,
    [property: JsonPropertyName("methods")] IReadOnlyList<string> Methods
);

public sealed record GraphCountsDto
(
    [property: JsonPropertyName("nodes")] int Nodes,
    [property: JsonPropertyName("edges")] int Edges,
    [property: JsonPropertyName("commits")] int Commits
);

/// <summary>Contract v2 UploadMeta.</summary>
public sealed record GraphMetaDto
(
    [property: JsonPropertyName("productId")] string ProductId,
    [property: JsonPropertyName("sourceId")] string SourceId,
    [property: JsonPropertyName("solution")] string Solution,
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("generatedAt")] string GeneratedAt,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("counts")] GraphCountsDto Counts
);

/// <summary>The graph in the contract shape. This is the content of the --out file.</summary>
public sealed record PublishGraph
(
    [property: JsonPropertyName("meta")] GraphMetaDto Meta,
    [property: JsonPropertyName("nodes")] IReadOnlyList<GraphNodeDto> Nodes,
    [property: JsonPropertyName("edges")] IReadOnlyList<GraphEdgeDto> Edges,
    [property: JsonPropertyName("commits")] IReadOnlyList<GraphCommitDto> Commits
);

public static class PublishJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };
}
