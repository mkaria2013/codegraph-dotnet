using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeGraph.Shared;

/// <summary>
/// Procedure, table, and join facts exported by the database scanner.
/// </summary>
public sealed class DbGraphFile
{
    public int Version { get; set; }

    [JsonPropertyName("generated_at")]
    public string? GeneratedAt { get; set; }

    [JsonPropertyName("source_max_modify_date")]
    public string? SourceMaxModifyDate { get; set; }

    public List<DbProcedure> Procedures { get; set; } = [];

    public List<DbTable> Tables { get; set; } = [];

    public List<DbUse> Uses { get; set; } = [];

    public List<DbUse> Writes { get; set; } = [];

    public List<DbJoin> Joins { get; set; } = [];
}

public sealed class DbProcedure
{
    public string Name { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;
}

public sealed class DbTable
{
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("column_count")]
    public int ColumnCount { get; set; }
}

public sealed class DbUse
{
    public string Procedure { get; set; } = string.Empty;

    public string Table { get; set; } = string.Empty;
}

public sealed class DbJoin
{
    [JsonPropertyName("from_table")]
    public string FromTable { get; set; } = string.Empty;

    [JsonPropertyName("from_column")]
    public string FromColumn { get; set; } = string.Empty;

    [JsonPropertyName("to_table")]
    public string ToTable { get; set; } = string.Empty;

    [JsonPropertyName("to_column")]
    public string ToColumn { get; set; } = string.Empty;

    [JsonPropertyName("support_count")]
    public int SupportCount { get; set; }

    public string Source { get; set; } = string.Empty;
}

/// <summary>
/// Turns a database export into graph nodes for the procedures the code calls.
/// </summary>
public static class DbGraph
{
    public const int Version = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string ProcedureId(string name) => "db:proc:" + name;

    public static string TableId(string name) => "db:table:" + name;

    public static string? ProcedureName(string methodId) =>
        methodId.StartsWith("db:proc:", StringComparison.Ordinal) ? methodId["db:proc:".Length..] : null;

    /// <summary>
    /// Reads the export. A missing, unreadable, or unknown-version file is a skip, not a failure of the code extract.
    /// </summary>
    public static bool TryLoad(string? path, out DbGraphFile? file, out string? error)
    {
        file = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "CodeGraph:DbGraphPath is not set.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"Database export was not found: {path}";
            return false;
        }

        try
        {
            file = JsonSerializer.Deserialize<DbGraphFile>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException exception)
        {
            error = $"Database export is not valid JSON: {exception.Message}";
            return false;
        }

        if (file is null)
        {
            error = "Database export is empty.";
            return false;
        }

        if (file.Version != Version)
        {
            error = $"Database export version {file.Version} is not supported. Expected {Version}.";
            file = null;
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Reports whether the MCP should treat the database graph as imported, and whether the export is stale.
    /// </summary>
    public static (bool Imported, string? GeneratedAt, string? Warning) Status(bool enabled, string? path)
    {
        if (!enabled || !TryLoad(path, out DbGraphFile? file, out _) || file is null)
        {
            return (false, null, null);
        }

        string? warning = null;
        if (DateTime.TryParse(file.GeneratedAt, out DateTime generated)
            && DateTime.Now - generated > TimeSpan.FromDays(2))
        {
            warning = $"Database export is older than 2 days ({file.GeneratedAt}).";
        }

        return (true, file.GeneratedAt, warning);
    }

    /// <summary>
    /// Keeps procedures the code calls, the tables those procedures read, and the joins between those tables.
    /// </summary>
    public static DbGraphSelection SelectForCode(DbGraphFile file, IReadOnlySet<string> calledProcedureIds)
    {
        HashSet<string> known = file.Procedures
            .Select(procedure => ProcedureId(procedure.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> missing = calledProcedureIds
            .Where(id => !known.Contains(id))
            .Select(id => ProcedureName(id) ?? id)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Dictionary<string, List<string>> calledNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (string id in calledProcedureIds.Order(StringComparer.Ordinal))
        {
            string? name = ProcedureName(id);
            if (name is null)
            {
                continue;
            }

            if (!calledNames.TryGetValue(name, out List<string>? spellings))
            {
                spellings = [];
                calledNames[name] = spellings;
            }

            spellings.Add(name);
        }

        int unused = file.Procedures.Count
        (
            procedure => string.Equals(procedure.Kind, "procedure", StringComparison.OrdinalIgnoreCase)
                && !calledNames.ContainsKey(procedure.Name)
        );

        Dictionary<string, string> tableCase = new(StringComparer.OrdinalIgnoreCase);
        foreach (DbTable table in file.Tables)
        {
            tableCase.TryAdd(table.Name, table.Name);
        }

        string Table(string name) => tableCase.TryGetValue(name, out string? canonical) ? canonical : name;

        HashSet<string> readTables = file.Uses
            .Concat(file.Writes)
            .Where(use => calledNames.ContainsKey(use.Procedure))
            .Select(use => use.Table)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> tableNames = new(readTables, StringComparer.OrdinalIgnoreCase);
        foreach (DbJoin join in file.Joins)
        {
            bool fromRead = readTables.Contains(join.FromTable);
            bool toRead = readTables.Contains(join.ToTable);
            if (fromRead || toRead)
            {
                tableNames.Add(join.FromTable);
                tableNames.Add(join.ToTable);
            }
        }

        List<DbJoin> joins = file.Joins
            .Where(join => tableNames.Contains(join.FromTable) && tableNames.Contains(join.ToTable))
            .ToList();

        DateTime now = DateTime.UtcNow;
        List<CodeNode> nodes = [];
        foreach (string table in tableNames.Select(Table).OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            string summary = string.Join
            (
                "\n",
                joins
                    .Where(join => join.FromTable.Equals(table, StringComparison.OrdinalIgnoreCase)
                        || join.ToTable.Equals(table, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(join => join.SupportCount)
                    .ThenBy(join => join.FromTable, StringComparer.OrdinalIgnoreCase)
                    .Take(8)
                    .Select(join => $"{join.FromTable}.{join.FromColumn} = {join.ToTable}.{join.ToColumn} (support {join.SupportCount}, {join.Source})")
            );
            nodes.Add(Node(TableId(table), table, "Table", "Table", summary, now));
        }

        List<CodeEdge> edges = [];
        foreach (DbUse use in file.Uses.Where(use => calledNames.ContainsKey(use.Procedure) && tableNames.Contains(use.Table)))
        {
            foreach (string spelling in calledNames[use.Procedure])
            {
                edges.Add(new CodeEdge(ProcedureId(spelling), TableId(Table(use.Table)), "reads"));
            }
        }

        foreach (DbUse write in file.Writes.Where(write => calledNames.ContainsKey(write.Procedure) && tableNames.Contains(write.Table)))
        {
            foreach (string spelling in calledNames[write.Procedure])
            {
                edges.Add(new CodeEdge(ProcedureId(spelling), TableId(Table(write.Table)), "writes"));
            }
        }

        foreach (DbJoin join in joins)
        {
            edges.Add(new CodeEdge(TableId(Table(join.FromTable)), TableId(Table(join.ToTable)), "joins"));
        }

        return new DbGraphSelection(nodes, edges.Distinct().ToList(), missing, unused);
    }

    /// <summary>
    /// Returns the catalog spelling of a table name, or null when the export has no such table.
    /// </summary>
    public static string? FindTable(string? path, string name)
    {
        if (!TryLoad(path, out DbGraphFile? file, out _) || file is null)
        {
            return null;
        }

        return file.Tables
            .Select(table => table.Name)
            .FirstOrDefault(table => string.Equals(table, name, StringComparison.OrdinalIgnoreCase));
    }

    public static CodeNode ProcedureNode(string name, DateTime now) =>
        Node(ProcedureId(name), name, "StoredProcedure", "StoredProcedure", null, now);

    private static CodeNode Node(string id, string name, string layer, string memberKind, string? summary, DateTime now)
    {
        return new CodeNode
        (
            MethodId: id,
            Name: name,
            ClassName: layer,
            Namespace: "db",
            Layer: layer,
            FilePath: string.Empty,
            LineStart: null,
            LineEnd: null,
            Summary: string.IsNullOrEmpty(summary) ? null : summary,
            BodyHash: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(summary ?? name))),
            LastSeen: now,
            Active: true,
            MemberKind: memberKind
        );
    }
}

public sealed record DbGraphSelection
(
    IReadOnlyList<CodeNode> Nodes,
    IReadOnlyList<CodeEdge> Edges,
    IReadOnlyList<string> MissingProcedures,
    int UnusedProcedures
);
