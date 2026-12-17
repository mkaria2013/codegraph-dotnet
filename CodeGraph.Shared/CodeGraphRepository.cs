using System.Data;
using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace CodeGraph.Shared;

/// <summary>
/// Provides Dapper access to the CodeGraph database.
/// Readable fields are encrypted. Lookup columns store keyed hashes.
/// </summary>
public sealed class CodeGraphRepository(IOptions<CodeGraphOptions> options)
{
    private readonly CodeGraphProtector _protector = CodeGraphProtector.Create(options.Value.EncryptionKey);
    private readonly string _connectionString = Validate(options.Value.ConnectionString);
    private readonly string _productId = string.IsNullOrWhiteSpace(options.Value.ProductId)
        ? "default"
        : options.Value.ProductId;
    private readonly string _sourceId = string.IsNullOrWhiteSpace(options.Value.SourceId)
        ? "main"
        : options.Value.SourceId;
    private readonly bool _readByProduct = options.Value.ReadByProduct;

    /// <summary>
    /// Returns the number of rows stored for the configured source.
    /// </summary>
    public async Task<int> GetNodeCountAsync()
    {
        await using SqlConnection connection = CreateConnection();
        return await connection.ExecuteScalarAsync<int>
        (
            "SELECT COUNT(1) FROM dbo.Nodes WHERE SourceId = @SourceId;",
            new { SourceId = _sourceId }
        );
    }

    /// <summary>
    /// Returns nodes for the configured source, keyed by their plaintext identifier.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, CodeNode>> GetAllNodesAsync()
    {
        const string sql = """
            SELECT Payload, LastSeen, Active, ProductId, SourceId
            FROM dbo.Nodes
            WHERE SourceId = @SourceId;
            """;

        await using SqlConnection connection = CreateConnection();
        await EnsureEncryptedAsync(connection, transaction: null);
        IEnumerable<NodeRow> rows = await connection.QueryAsync<NodeRow>(sql, new { SourceId = _sourceId });
        return rows.Select(ToNode).ToDictionary(node => node.MethodId, StringComparer.Ordinal);
    }

    /// <summary>
    /// Returns plaintext edges of the requested types. Used to keep database facts when an import is skipped.
    /// </summary>
    public async Task<IReadOnlyList<CodeEdge>> GetDatabaseEdgesAsync(IEnumerable<string> plainMethodIds)
    {
        Dictionary<string, string> idByKey = new(StringComparer.OrdinalIgnoreCase);
        foreach (string methodId in plainMethodIds)
        {
            idByKey[_protector.MethodIdKey(methodId)] = methodId;
        }

        const string sql = """
            SELECT CallerId, CalleeId, EdgeTypeKey
            FROM dbo.Edges
            WHERE SourceId = @SourceId
              AND
              (
                  EdgeTypeKey = @ReadsKey
                  OR EdgeTypeKey = @WritesKey
                  OR EdgeTypeKey = @JoinsKey
              );
            """;
        await using SqlConnection connection = CreateConnection();
        IEnumerable<StoredEdgeRow> rows = await connection.QueryAsync<StoredEdgeRow>
        (
            sql,
            new
            {
                SourceId = _sourceId,
                ReadsKey = _protector.EdgeTypeKey("reads"),
                WritesKey = _protector.EdgeTypeKey("writes"),
                JoinsKey = _protector.EdgeTypeKey("joins")
            }
        );
        List<CodeEdge> edges = [];
        foreach (StoredEdgeRow row in rows)
        {
            if (row.EdgeTypeKey is null
                || !idByKey.TryGetValue(row.CallerId, out string? caller)
                || !idByKey.TryGetValue(row.CalleeId, out string? callee))
            {
                continue;
            }

            string? edgeType = _protector.ResolveEdgeType(row.EdgeTypeKey);
            if (edgeType is null)
            {
                continue;
            }

            edges.Add(new CodeEdge(caller, callee, edgeType));
        }

        return edges;
    }

    /// <summary>
    /// Persists a complete or incremental extraction in one transaction for the configured source.
    /// A full save replaces every row for the source with ciphertext.
    /// </summary>
    public async Task SaveExtractionAsync
    (
        IReadOnlyCollection<CodeNode> nodes,
        IReadOnlyCollection<CodeEdge> edges,
        IReadOnlyCollection<string> affectedCallerIds,
        IReadOnlyCollection<string> missingIds,
        bool fullBuild,
        bool replaceDatabaseEdges = false,
        bool replaceExecutes = false
    )
    {
        const string upsertNodeSql = """
            UPDATE dbo.Nodes
            SET Name = '', ClassName = '', Namespace = '', Layer = '', FilePath = '',
                LineStart = NULL, LineEnd = NULL, Summary = NULL, BodyHash = @BodyHash,
                LastSeen = @LastSeen, Active = 1, MemberKind = '', RoutePath = NULL,
                ProductId = @ProductId, Role = NULL, Payload = @Payload, LayerKey = @LayerKey
            WHERE SourceId = @SourceId AND MethodId = @MethodId;
            IF @@ROWCOUNT = 0
            BEGIN
                INSERT dbo.Nodes
                    (MethodId, Name, ClassName, Namespace, Layer, FilePath, LineStart,
                     LineEnd, Summary, BodyHash, LastSeen, Active, MemberKind, RoutePath,
                     ProductId, SourceId, Role, Payload, LayerKey)
                VALUES
                    (@MethodId, '', '', '', '', '', NULL,
                     NULL, NULL, @BodyHash, @LastSeen, 1, '', NULL,
                     @ProductId, @SourceId, NULL, @Payload, @LayerKey);
            END;
            """;
        const string insertEdgeSql = """
            IF EXISTS
               (
                   SELECT 1
                   FROM dbo.Nodes
                   WHERE SourceId = @SourceId AND MethodId = @CallerId
               )
               AND EXISTS
               (
                   SELECT 1
                   FROM dbo.Nodes
                   WHERE SourceId = @SourceId AND MethodId = @CalleeId
               )
               AND NOT EXISTS
               (
                   SELECT 1
                   FROM dbo.Edges
                   WHERE SourceId = @SourceId
                     AND CallerId = @CallerId
                     AND CalleeId = @CalleeId
                     AND EdgeTypeKey = @EdgeTypeKey
               )
            BEGIN
                INSERT dbo.Edges (CallerId, CalleeId, EdgeType, EdgeTypeKey, ProductId, SourceId)
                VALUES (@CallerId, @CalleeId, '', @EdgeTypeKey, @ProductId, @SourceId);
            END;
            """;

        await using SqlConnection connection = CreateConnection();
        await connection.OpenAsync();
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        try
        {
            await EnsureSchemaAsync(connection, transaction);
            if (fullBuild)
            {
                await connection.ExecuteAsync
                (
                    "DELETE FROM dbo.Edges WHERE SourceId = @SourceId;",
                    new { SourceId = _sourceId },
                    transaction
                );
                await connection.ExecuteAsync
                (
                    "DELETE FROM dbo.Nodes WHERE SourceId = @SourceId;",
                    new { SourceId = _sourceId },
                    transaction
                );
            }
            else
            {
                await EnsureEncryptedAsync(connection, transaction);
            }

            foreach (CodeNode node in nodes)
            {
                await connection.ExecuteAsync(upsertNodeSql, BindNode(node), transaction);
            }

            if (!fullBuild)
            {
                await connection.ExecuteAsync
                (
                    """
                    DELETE FROM dbo.Edges
                    WHERE SourceId = @SourceId
                      AND
                      (
                          EdgeTypeKey = @HttpKey
                          OR EdgeTypeKey = @RouteKey
                          OR EdgeTypeKey = @RendersKey
                          OR EdgeTypeKey = @ContainsKey
                          OR EdgeTypeKey = @ReferencesKey
                      );
                    """,
                    new
                    {
                        SourceId = _sourceId,
                        HttpKey = _protector.EdgeTypeKey("http"),
                        RouteKey = _protector.EdgeTypeKey("route"),
                        RendersKey = _protector.EdgeTypeKey("renders"),
                        ContainsKey = _protector.EdgeTypeKey("contains"),
                        ReferencesKey = _protector.EdgeTypeKey("references")
                    },
                    transaction
                );
                if (replaceDatabaseEdges)
                {
                    await connection.ExecuteAsync
                    (
                        """
                        DELETE FROM dbo.Edges
                        WHERE SourceId = @SourceId
                          AND
                          (
                              EdgeTypeKey = @ReadsKey
                              OR EdgeTypeKey = @WritesKey
                              OR EdgeTypeKey = @JoinsKey
                          );
                        """,
                        new
                        {
                            SourceId = _sourceId,
                            ReadsKey = _protector.EdgeTypeKey("reads"),
                            WritesKey = _protector.EdgeTypeKey("writes"),
                            JoinsKey = _protector.EdgeTypeKey("joins")
                        },
                        transaction
                    );
                }
                if (replaceExecutes)
                {
                    await connection.ExecuteAsync
                    (
                        "DELETE FROM dbo.Edges WHERE SourceId = @SourceId AND EdgeTypeKey = @ExecutesKey;",
                        new { SourceId = _sourceId, ExecutesKey = _protector.EdgeTypeKey("executes") },
                        transaction
                    );
                }
                foreach (string callerId in affectedCallerIds)
                {
                    await connection.ExecuteAsync
                    (
                        """
                        DELETE FROM dbo.Edges
                        WHERE SourceId = @SourceId
                          AND CallerId = @CallerId
                          AND
                          (
                              EdgeTypeKey = @CallsKey
                              OR EdgeTypeKey = @ImplementsKey
                          );
                        """,
                        new
                        {
                            SourceId = _sourceId,
                            CallerId = _protector.MethodIdKey(callerId),
                            CallsKey = _protector.EdgeTypeKey("calls"),
                            ImplementsKey = _protector.EdgeTypeKey("implements")
                        },
                        transaction
                    );
                }
            }

            foreach (CodeEdge edge in edges)
            {
                await connection.ExecuteAsync(insertEdgeSql, BindEdge(edge), transaction);
            }

            foreach (string methodId in missingIds)
            {
                await connection.ExecuteAsync
                (
                    """
                    UPDATE dbo.Nodes
                    SET Active = 0
                    WHERE SourceId = @SourceId AND MethodId = @MethodId;
                    """,
                    new { SourceId = _sourceId, MethodId = _protector.MethodIdKey(methodId) },
                    transaction
                );
            }

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    /// <summary>
    /// Finds active members in the configured source, or in every source of the product when product reads are on.
    /// </summary>
    public async Task<IReadOnlyList<CodeNode>> FindMethodsAsync(string value, int limit = 50)
    {
        IReadOnlyList<CodeNode> active = await LoadActiveNodesAsync();
        return CodeGraphSearch.FindMethods(active, value, limit);
    }

    /// <summary>
    /// Returns an active node by exact plaintext identifier.
    /// Product reads require <paramref name="sourceId"/> when the same identifier exists in more than one source.
    /// </summary>
    public async Task<CodeNode?> GetMethodAsync(string methodId, string? sourceId = null)
    {
        string sql = _readByProduct
            ? """
              SELECT Payload, LastSeen, Active, ProductId, SourceId
              FROM dbo.Nodes
              WHERE ProductId = @ProductId
                AND MethodId = @MethodId
                AND Active = 1
                AND (@SourceId IS NULL OR SourceId = @SourceId);
              """
            : """
              SELECT Payload, LastSeen, Active, ProductId, SourceId
              FROM dbo.Nodes
              WHERE SourceId = @SourceId AND MethodId = @MethodId AND Active = 1;
              """;

        await using SqlConnection connection = CreateConnection();
        await EnsureEncryptedAsync(connection, transaction: null, productScope: _readByProduct);
        List<NodeRow> rows = (await connection.QueryAsync<NodeRow>
        (
            sql,
            new
            {
                ProductId = _productId,
                SourceId = _readByProduct
                    ? (string.IsNullOrWhiteSpace(sourceId) ? null : sourceId)
                    : _sourceId,
                MethodId = _protector.MethodIdKey(methodId)
            }
        )).ToList();
        if (rows.Count == 0)
        {
            return null;
        }

        if (rows.Count > 1)
        {
            string sources = string.Join
            (
                ", ",
                rows
                    .Select(row => row.SourceId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            );
            throw new InvalidOperationException
            (
                $"method_id exists in more than one source: {sources}. Pass source_id."
            );
        }

        return ToNode(rows[0]);
    }

    /// <summary>
    /// Returns active members in a layer for the configured source, or for the whole product.
    /// </summary>
    public async Task<IReadOnlyList<CodeNode>> GetLayerAsync(string layer, int limit = 200)
    {
        string sql = _readByProduct
            ? """
              SELECT Payload, LastSeen, Active, ProductId, SourceId
              FROM dbo.Nodes
              WHERE ProductId = @ProductId AND Active = 1 AND LayerKey = @LayerKey;
              """
            : """
              SELECT Payload, LastSeen, Active, ProductId, SourceId
              FROM dbo.Nodes
              WHERE SourceId = @SourceId AND Active = 1 AND LayerKey = @LayerKey;
              """;

        await using SqlConnection connection = CreateConnection();
        await EnsureEncryptedAsync(connection, transaction: null, productScope: _readByProduct);
        IEnumerable<NodeRow> rows = await connection.QueryAsync<NodeRow>
        (
            sql,
            new
            {
                ProductId = _productId,
                SourceId = _sourceId,
                LayerKey = _protector.LayerKey(layer)
            }
        );
        return rows
            .Select(ToNode)
            .OrderBy(node => node.Namespace, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.ClassName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 200))
            .ToList();
    }

    /// <summary>
    /// Traverses active callers or callees breadth-first inside one source.
    /// Product reads resolve that source from the node, or from <paramref name="sourceId"/> when the identifier is shared.
    /// </summary>
    public async Task<IReadOnlyList<GraphNodeResult>> TraverseAsync
    (
        string methodId,
        int depth,
        bool callers,
        int limit = 100,
        string? sourceId = null
    )
    {
        CodeNode? root = await GetMethodAsync(methodId, sourceId);
        if (root is null)
        {
            return [];
        }

        int safeDepth = Math.Clamp(depth, 1, 5);
        int safeLimit = Math.Clamp(limit, 1, 500);
        List<GraphNodeResult> results = [];
        HashSet<string> visited = new(StringComparer.Ordinal) { methodId };
        Queue<(string MethodId, int Depth)> pending = new();
        pending.Enqueue((methodId, 0));
        string walkSource = root.SourceId;

        await using SqlConnection connection = CreateConnection();
        await EnsureEncryptedAsync(connection, transaction: null, productScope: _readByProduct);
        while (pending.Count > 0 && results.Count < safeLimit)
        {
            (string currentId, int currentDepth) = pending.Dequeue();
            if (currentDepth >= safeDepth)
            {
                continue;
            }

            IEnumerable<GraphNodeResult> neighbors = callers
                ? await GetCallerNeighborsAsync(connection, currentId, currentDepth + 1, walkSource)
                : await GetCalleeNeighborsAsync(connection, currentId, currentDepth + 1, walkSource);

            foreach (GraphNodeResult neighbor in neighbors)
            {
                // Table-to-table joins are not call flow; they are listed in each table's Summary instead.
                if (neighbor.EdgeType == "joins" || !visited.Add(neighbor.MethodId))
                {
                    continue;
                }

                results.Add(neighbor);
                pending.Enqueue((neighbor.MethodId, neighbor.Depth));
                if (results.Count >= safeLimit)
                {
                    break;
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Returns every direct active neighbor with its edge type, keeping one row per edge (a table can be both read and written).
    /// </summary>
    public async Task<IReadOnlyList<GraphNodeResult>> GetDirectNeighborsAsync(string methodId, string sourceId, bool callers)
    {
        await using SqlConnection connection = CreateConnection();
        await EnsureEncryptedAsync(connection, transaction: null, productScope: _readByProduct);
        IEnumerable<GraphNodeResult> neighbors = callers
            ? await GetCallerNeighborsAsync(connection, methodId, 1, sourceId)
            : await GetCalleeNeighborsAsync(connection, methodId, 1, sourceId);
        return neighbors.ToList();
    }

    /// <summary>
    /// Returns active members for a feature name in the configured source, grouped later by the caller.
    /// </summary>
    public async Task<IReadOnlyList<CodeNode>> GetFeatureStackAsync(string value, int limit = 80)
    {
        IReadOnlyList<CodeNode> active = await LoadActiveNodesAsync();
        return CodeGraphSearch.FindFeatureStack(active, value, limit);
    }

    private async Task<IReadOnlyList<CodeNode>> LoadActiveNodesAsync()
    {
        string sql = _readByProduct
            ? """
              SELECT Payload, LastSeen, Active, ProductId, SourceId
              FROM dbo.Nodes
              WHERE ProductId = @ProductId AND Active = 1;
              """
            : """
              SELECT Payload, LastSeen, Active, ProductId, SourceId
              FROM dbo.Nodes
              WHERE SourceId = @SourceId AND Active = 1;
              """;

        await using SqlConnection connection = CreateConnection();
        await EnsureEncryptedAsync(connection, transaction: null, productScope: _readByProduct);
        IEnumerable<NodeRow> rows = await connection.QueryAsync<NodeRow>
        (
            sql,
            new { ProductId = _productId, SourceId = _sourceId }
        );
        return rows.Select(ToNode).ToList();
    }

    private async Task<IEnumerable<GraphNodeResult>> GetCallerNeighborsAsync
    (
        SqlConnection connection,
        string methodId,
        int depth,
        string sourceId
    )
    {
        const string sql = """
            SELECT DISTINCT n.Payload, e.EdgeTypeKey, CAST(NULL AS nvarchar(20)) AS EdgeTypeOverride,
                   @Depth AS Depth
            FROM dbo.Edges e
            INNER JOIN dbo.Nodes n
                ON n.SourceId = e.SourceId
               AND n.MethodId = e.CallerId
               AND n.Active = 1
            WHERE e.SourceId = @SourceId
              AND e.CalleeId = @MethodId
            UNION
            SELECT DISTINCT caller.Payload, CAST(NULL AS varbinary(32)) AS EdgeTypeKey,
                   N'calls' AS EdgeTypeOverride, @Depth AS Depth
            FROM dbo.Edges implementation
            INNER JOIN dbo.Edges called
                ON called.SourceId = implementation.SourceId
               AND called.CalleeId = implementation.CalleeId
               AND called.EdgeTypeKey = @CallsKey
            INNER JOIN dbo.Nodes caller
                ON caller.SourceId = called.SourceId
               AND caller.MethodId = called.CallerId
               AND caller.Active = 1
            WHERE implementation.SourceId = @SourceId
              AND implementation.CallerId = @MethodId
              AND implementation.EdgeTypeKey = @ImplementsKey;
            """;
        IEnumerable<NeighborRow> rows = await connection.QueryAsync<NeighborRow>
        (
            sql,
            new
            {
                SourceId = sourceId,
                MethodId = _protector.MethodIdKey(methodId),
                Depth = depth,
                CallsKey = _protector.EdgeTypeKey("calls"),
                ImplementsKey = _protector.EdgeTypeKey("implements")
            }
        );
        return rows.Select(ToGraph).Where(node => node is not null).Cast<GraphNodeResult>();
    }

    private async Task<IEnumerable<GraphNodeResult>> GetCalleeNeighborsAsync
    (
        SqlConnection connection,
        string methodId,
        int depth,
        string sourceId
    )
    {
        const string sql = """
            SELECT DISTINCT n.Payload, e.EdgeTypeKey, CAST(NULL AS nvarchar(20)) AS EdgeTypeOverride,
                   @Depth AS Depth
            FROM dbo.Edges e
            INNER JOIN dbo.Nodes n
                ON n.SourceId = e.SourceId
               AND n.MethodId = e.CalleeId
               AND n.Active = 1
            WHERE e.SourceId = @SourceId
              AND e.CallerId = @MethodId
            UNION
            SELECT DISTINCT impl.Payload, CAST(NULL AS varbinary(32)) AS EdgeTypeKey,
                   N'implements' AS EdgeTypeOverride, @Depth AS Depth
            FROM dbo.Edges called
            INNER JOIN dbo.Edges implementation
                ON implementation.SourceId = called.SourceId
               AND implementation.CalleeId = called.CalleeId
               AND implementation.EdgeTypeKey = @ImplementsKey
            INNER JOIN dbo.Nodes impl
                ON impl.SourceId = implementation.SourceId
               AND impl.MethodId = implementation.CallerId
               AND impl.Active = 1
            WHERE called.SourceId = @SourceId
              AND called.CallerId = @MethodId
              AND called.EdgeTypeKey = @CallsKey;
            """;
        IEnumerable<NeighborRow> rows = await connection.QueryAsync<NeighborRow>
        (
            sql,
            new
            {
                SourceId = sourceId,
                MethodId = _protector.MethodIdKey(methodId),
                Depth = depth,
                CallsKey = _protector.EdgeTypeKey("calls"),
                ImplementsKey = _protector.EdgeTypeKey("implements")
            }
        );
        return rows.Select(ToGraph).Where(node => node is not null).Cast<GraphNodeResult>();
    }

    private object BindNode(CodeNode node)
    {
        /* Text columns stay blank. Names and signatures live in Payload. */
        return new
        {
            MethodId = _protector.MethodIdKey(node.MethodId),
            BodyHash = new string('0', 64),
            node.LastSeen,
            ProductId = _productId,
            SourceId = _sourceId,
            Payload = _protector.EncryptNode(node),
            LayerKey = _protector.LayerKey(node.Layer)
        };
    }

    private object BindEdge(CodeEdge edge)
    {
        return new
        {
            CallerId = _protector.MethodIdKey(edge.CallerId),
            CalleeId = _protector.MethodIdKey(edge.CalleeId),
            EdgeTypeKey = _protector.EdgeTypeKey(edge.EdgeType),
            ProductId = _productId,
            SourceId = _sourceId
        };
    }

    private CodeNode ToNode(NodeRow row)
    {
        if (row.Payload is null)
        {
            throw new CodeGraphLegacyPlaintextException();
        }

        return _protector.Decrypt(row.Payload).ToNode(row.LastSeen, row.Active, row.ProductId, row.SourceId);
    }

    private GraphNodeResult? ToGraph(NeighborRow row)
    {
        if (row.Payload is null)
        {
            throw new CodeGraphLegacyPlaintextException();
        }

        NodePayload payload = _protector.Decrypt(row.Payload);
        string? edgeType = row.EdgeTypeOverride
            ?? _protector.ResolveEdgeType(row.EdgeTypeKey ?? throw new CryptographicException("Edge type key is missing."));
        if (edgeType is null)
        {
            return null;
        }

        return new GraphNodeResult
        (
            payload.MethodId,
            payload.Name,
            payload.ClassName,
            payload.Namespace,
            payload.Layer,
            payload.FilePath,
            payload.LineStart,
            row.Depth,
            edgeType
        );
    }

    private async Task EnsureSchemaAsync(SqlConnection connection, SqlTransaction transaction)
    {
        int? width = await connection.ExecuteScalarAsync<int?>
        (
            "SELECT COL_LENGTH(N'dbo.Nodes', N'Payload');",
            transaction: transaction
        );
        if (width is null)
        {
            throw new InvalidOperationException
            (
                "CodeGraph schema is missing dbo.Nodes.Payload. Run sql/AlterCodeGraph.sql."
            );
        }
    }

    private async Task EnsureEncryptedAsync
    (
        SqlConnection connection,
        SqlTransaction? transaction,
        bool productScope = false
    )
    {
        string scopeSql = productScope
            ? "WHERE ProductId = @ProductId AND Payload IS NULL"
            : "WHERE SourceId = @SourceId AND Payload IS NULL";
        int legacy = await connection.ExecuteScalarAsync<int>
        (
            $"""
            SELECT CASE
                WHEN COL_LENGTH(N'dbo.Nodes', N'Payload') IS NULL THEN 1
                WHEN EXISTS
                (
                    SELECT 1
                    FROM dbo.Nodes
                    {scopeSql}
                ) THEN 1
                ELSE 0
            END;
            """,
            new { SourceId = _sourceId, ProductId = _productId },
            transaction
        );
        if (legacy == 1)
        {
            throw new CodeGraphLegacyPlaintextException();
        }
    }

    private SqlConnection CreateConnection() => new(_connectionString);

    private static string Validate(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("CodeGraph:ConnectionString is required.");
        }

        return connectionString;
    }

    private sealed class NodeRow
    {
        public byte[]? Payload { get; set; }

        public DateTime LastSeen { get; set; }

        public bool Active { get; set; }

        public string ProductId { get; set; } = string.Empty;

        public string SourceId { get; set; } = string.Empty;
    }

    private sealed class StoredEdgeRow
    {
        public string CallerId { get; set; } = string.Empty;

        public string CalleeId { get; set; } = string.Empty;

        public byte[]? EdgeTypeKey { get; set; }
    }

    private sealed class NeighborRow
    {
        public byte[]? Payload { get; set; }

        public byte[]? EdgeTypeKey { get; set; }

        public string? EdgeTypeOverride { get; set; }

        public int Depth { get; set; }
    }
}
