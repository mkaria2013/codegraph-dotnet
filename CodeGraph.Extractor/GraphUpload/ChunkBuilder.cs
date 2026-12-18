using System.Text;
using System.Text.Json;

namespace CodeGraph.Extractor.Publish;

/// <summary>
/// Splits a graph into upload chunks. Each chunk body is UTF-8 JSON of at most 2 MiB.
/// </summary>
public static class ChunkBuilder
{
    public const int ProtocolVersion = 1;
    public const int MaxChunkBytes = 2 * 1024 * 1024;
    // Default 1 MiB: at most about 3500 rows per chunk keeps one web trigger call well under the Forge time limit (D-013).
    public const int DefaultChunkBytes = 1024 * 1024;
    public const int MaxChunks = 500;

    /// <summary>Space kept for the envelope (protocol, ids and separators).</summary>
    private const int EnvelopeReserve = 4 * 1024;

    private sealed class Group
    {
        public List<string> Nodes { get; } = [];

        public List<string> Edges { get; } = [];

        public List<string> Commits { get; } = [];

        public long Bytes { get; set; }

        public bool IsEmpty => Nodes.Count == 0 && Edges.Count == 0 && Commits.Count == 0;
    }

    /// <summary>
    /// Returns the raw body of each chunk. Chunk 0 has the meta.
    /// </summary>
    public static IReadOnlyList<byte[]> Build(PublishGraph graph, string uploadId, int maxBytes = MaxChunkBytes)
    {
        string metaJson = JsonSerializer.Serialize(graph.Meta, PublishJson.Options);
        long budget = maxBytes - EnvelopeReserve - Encoding.UTF8.GetByteCount(metaJson);
        if (budget < 1024)
        {
            throw new InvalidOperationException("The chunk size limit is too small.");
        }

        List<Group> groups = [new Group()];
        void Add(string json, Func<Group, List<string>> select)
        {
            int size = Encoding.UTF8.GetByteCount(json) + 1;
            if (size > budget)
            {
                throw new InvalidOperationException("One item is larger than a chunk.");
            }

            if (groups[^1].Bytes + size > budget)
            {
                groups.Add(new Group());
            }

            Group group = groups[^1];
            group.Bytes += size;
            select(group).Add(json);
        }

        foreach (GraphNodeDto node in graph.Nodes)
        {
            Add(JsonSerializer.Serialize(node, PublishJson.Options), group => group.Nodes);
        }

        foreach (GraphEdgeDto edge in graph.Edges)
        {
            Add(JsonSerializer.Serialize(edge, PublishJson.Options), group => group.Edges);
        }

        foreach (GraphCommitDto commit in graph.Commits)
        {
            Add(JsonSerializer.Serialize(commit, PublishJson.Options), group => group.Commits);
        }

        int total = groups.Count;
        if (total > MaxChunks)
        {
            throw new InvalidOperationException($"The graph needs {total} chunks. The limit is {MaxChunks}.");
        }

        List<byte[]> bodies = [];
        for (int index = 0; index < total; index++)
        {
            Group group = groups[index];
            StringBuilder body = new();
            body.Append("{\"protocol\":").Append(ProtocolVersion);
            body.Append(",\"uploadId\":").Append(JsonSerializer.Serialize(uploadId));
            body.Append(",\"sourceId\":").Append(JsonSerializer.Serialize(graph.Meta.SourceId, PublishJson.Options));
            body.Append(",\"index\":").Append(index);
            body.Append(",\"total\":").Append(total);
            if (index == 0)
            {
                body.Append(",\"meta\":").Append(metaJson);
            }

            AppendArray(body, "nodes", group.Nodes);
            AppendArray(body, "edges", group.Edges);
            AppendArray(body, "commits", group.Commits);
            body.Append('}');
            byte[] bytes = Encoding.UTF8.GetBytes(body.ToString());
            if (bytes.Length > maxBytes)
            {
                throw new InvalidOperationException($"Chunk {index} is {bytes.Length} bytes. The limit is {maxBytes}.");
            }

            bodies.Add(bytes);
        }

        return bodies;
    }

    private static void AppendArray(StringBuilder body, string name, List<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        body.Append(",\"").Append(name).Append("\":[").Append(string.Join(',', items)).Append(']');
    }
}
