using System.Text.RegularExpressions;

namespace CodeGraph.Extractor;

/// <summary>One stored procedure found in a .sql file.</summary>
/// <param name="Name">Canonical name: schema.name without brackets. The schema is "dbo" when the script gives none.</param>
/// <param name="FilePath">Full path of the .sql file.</param>
/// <param name="Line">1-based line of the CREATE statement.</param>
/// <param name="Reads">Table names the body reads (schema removed).</param>
/// <param name="Writes">Table names the body writes (schema removed).</param>
/// <param name="Calls">Canonical names (schema.name) of procedures the body runs with a static EXEC.</param>
public sealed record SqlProcedure
(
    string Name,
    string FilePath,
    int Line,
    IReadOnlySet<string> Reads,
    IReadOnlySet<string> Writes,
    IReadOnlyCollection<string> Calls
);

/// <summary>One table found in a CREATE TABLE statement.</summary>
public sealed record SqlTable(string Name, string FilePath, int Line);

/// <summary>
/// Stored procedures, tables and views found in .sql files. Best effort, regex based.
/// Limits: dynamic SQL (EXEC of a string) is not read. Static EXEC calls to other procedures are linked.
/// A name that is built at run time is not seen. Table names of two databases with the same name are merged.
/// </summary>
public sealed class SqlCatalog
{
    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git", "packages", ".vs"];

    private const long MaxFileBytes = 4 * 1024 * 1024;

    private static readonly Regex BlockComment = new(@"/\*.*?\*/", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex LineComment = new(@"--[^\r\n]*", RegexOptions.Compiled);

    private static readonly Regex StringLiteral = new(@"'(?:[^']|'')*'", RegexOptions.Compiled | RegexOptions.Singleline);

    private const string NamePart = @"(?:\[[^\]\r\n]+\]|""[^""\r\n]+""|[A-Za-z_#@][\w$#@]*)";

    private const string FullName = @"(?>" + NamePart + @"(?:\s*\.\s*" + NamePart + @"){0,2})";

    private static readonly Regex CreateProcedure = new
    (
        @"\bCREATE\s+(?:OR\s+ALTER\s+)?PROC(?:EDURE)?\s+(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex CreateView = new
    (
        @"\bCREATE\s+(?:OR\s+ALTER\s+)?VIEW\s+(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex CreateFunction = new
    (
        @"\bCREATE\s+(?:OR\s+ALTER\s+)?FUNCTION\s+(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    /// <summary>A function used as a row source, for example FROM [dbo].[UserCipherDetails](@UserId).</summary>
    private static readonly Regex FunctionSource = new
    (
        @"\b(?:FROM|JOIN|APPLY)\s+(?<name>" + FullName + @")\s*\(",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private const string FunctionMarker = "fn:";

    private static readonly Regex CreateTable = new
    (
        @"\bCREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex AnyCreate = new
    (
        @"\bCREATE\s+(?:OR\s+ALTER\s+)?(?:PROC(?:EDURE)?|VIEW|FUNCTION|TRIGGER|TABLE(?!\s+(?:IF\s+NOT\s+EXISTS\s+)?[\[""]?[#@]))\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex WriteInsert = new
    (
        @"\bINSERT\s+(?:INTO\s+)?(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex WriteUpdate = new
    (
        @"(?<!\bFOR\s)(?<!\bON\s)\bUPDATE\s+(?<name>" + FullName + @")(?!\s*\()",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex WriteDelete = new
    (
        @"(?<!\bON\s)\bDELETE\s+(?:FROM\s+)?(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex WriteMerge = new
    (
        @"\bMERGE\s+(?:INTO\s+)?(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex WriteTruncate = new
    (
        @"\bTRUNCATE\s+TABLE\s+(?<name>" + FullName + ")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex Source = new
    (
        @"\b(?:FROM|JOIN)\s+(?<name>" + FullName + @")(?!\s*[\(\.])(?:(?=\s+(?:AS\s+)?(?<alias>" + NamePart + ")))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex CteName = new
    (
        @"(?:\bWITH|,)\s*(?<name>" + NamePart + @")\s*(?:\([^)]*\)\s*)?AS\s*\(",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex ExecCall = new
    (
        @"\bEXEC(?:UTE)?\s+(?:@\w+\s*=\s*)?(?<name>" + FullName + @")(?!\s*[\(\.])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly HashSet<string> NotAlias = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "ON", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "JOIN", "GROUP", "ORDER", "HAVING", "UNION",
        "SET", "WITH", "OUTPUT", "WHEN", "USING", "OPTION", "FOR", "SELECT", "VALUES", "APPLY", "PIVOT", "UNPIVOT",
        "TABLESAMPLE", "INTO", "EXCEPT", "INTERSECT", "GO", "END", "BEGIN", "IF", "ELSE", "RETURN", "DECLARE", "EXEC",
        "EXECUTE", "OFFSET", "FETCH", "AS", "NOLOCK", "READUNCOMMITTED", "UPDATE", "DELETE", "INSERT"
    };

    private readonly Dictionary<string, SqlProcedure> _procedures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SqlTable> _tables = new(StringComparer.OrdinalIgnoreCase);

    public static SqlCatalog Empty { get; } = new();

    public IReadOnlyCollection<SqlProcedure> Procedures => _procedures.Values;

    public IReadOnlyCollection<SqlTable> Tables => _tables.Values;

    /// <summary>Number of .sql files that were read.</summary>
    public int FileCount { get; private set; }

    public bool HasProcedures => _procedures.Count > 0;

    /// <summary>
    /// Returns the canonical procedure name for a name that code passes, or null when no script defines it.
    /// A name without schema matches the "dbo" schema. Brackets and case are ignored.
    /// </summary>
    public string? ResolveProcedure(string? name)
    {
        string? normalized = NormalizeName(name);
        if (normalized is null)
        {
            return null;
        }

        if (_procedures.TryGetValue(normalized, out SqlProcedure? exact))
        {
            return exact.Name;
        }

        if (!normalized.Contains('.') && _procedures.TryGetValue("dbo." + normalized, out SqlProcedure? dbo))
        {
            return dbo.Name;
        }

        return null;
    }

    /// <summary>
    /// Removes brackets and double quotes, trims blanks, and returns null when the text is not a procedure-like name.
    /// </summary>
    public static string? NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string text = name.Trim().Replace("[", string.Empty).Replace("]", string.Empty).Replace("\"", string.Empty);
        text = Regex.Replace(text, @"\s*\.\s*", ".");
        string[] parts = text.Split('.');
        if (parts.Length is < 1 or > 3 || parts.Any(part => !Regex.IsMatch(part, @"^[A-Za-z_][\w$#@]*$")))
        {
            return null;
        }

        return string.Join('.', parts.Length == 3 ? parts[1..] : parts);
    }

    /// <summary>Scans every .sql file under a folder. Skips bin, obj, node_modules and .git.</summary>
    public static SqlCatalog Scan(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return new SqlCatalog();
        }

        List<(string Path, string Text)> files = [];
        foreach (string path in EnumerateSqlFiles(rootDirectory))
        {
            try
            {
                if (new FileInfo(path).Length <= MaxFileBytes)
                {
                    files.Add((path, File.ReadAllText(path)));
                }
            }
            catch (IOException)
            {
                /* A file that cannot be read is skipped. */
            }
            catch (UnauthorizedAccessException)
            {
                /* A file that cannot be read is skipped. */
            }
        }

        return Parse(files);
    }

    private static IEnumerable<string> EnumerateSqlFiles(string root)
    {
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            IEnumerable<string> children;
            IEnumerable<string> files;
            try
            {
                children = Directory.EnumerateDirectories(directory);
                files = Directory.EnumerateFiles(directory, "*.sql");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string file in files)
            {
                yield return file;
            }

            foreach (string child in children)
            {
                string name = Path.GetFileName(child);
                if (!SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    pending.Push(child);
                }
            }
        }
    }

    /// <summary>Builds a catalog from SQL text. Used by Scan and by tests.</summary>
    public static SqlCatalog Parse(IEnumerable<(string Path, string Text)> files)
    {
        SqlCatalog catalog = new();
        List<ParsedProcedure> parsed = [];
        Dictionary<string, ParsedView> views = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string path, string raw) in files.OrderBy(item => ScriptRank(item.Path)).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
        {
            catalog.FileCount++;
            string text = Clean(raw);
            catalog.ReadTables(path, text);
            List<(int Start, string Kind, string Name)> starts = [];
            foreach (Match match in CreateProcedure.Matches(text))
            {
                starts.Add((match.Index, "proc", match.Groups["name"].Value));
            }

            foreach (Match match in CreateView.Matches(text))
            {
                starts.Add((match.Index, "view", match.Groups["name"].Value));
            }

            foreach (Match match in CreateFunction.Matches(text))
            {
                starts.Add((match.Index, "view", match.Groups["name"].Value));
            }

            foreach (Match match in AnyCreate.Matches(text))
            {
                if (!starts.Any(item => item.Start == match.Index))
                {
                    starts.Add((match.Index, "other", string.Empty));
                }
            }

            starts.Sort((left, right) => left.Start.CompareTo(right.Start));
            for (int index = 0; index < starts.Count; index++)
            {
                (int start, string kind, string name) = starts[index];
                if (kind == "other")
                {
                    continue;
                }

                int end = index + 1 < starts.Count ? starts[index + 1].Start : text.Length;
                string body = text[start..end];
                int line = text.AsSpan(0, start).Count('\n') + 1;
                string? canonical = Canonical(name);
                if (canonical is null)
                {
                    continue;
                }

                (HashSet<string> reads, HashSet<string> writes) = ReadAccess(body);
                if (kind == "proc")
                {
                    parsed.Add(new ParsedProcedure(canonical, path, line, reads, writes, ReadCalls(body, canonical)));
                }
                else
                {
                    views.TryAdd(canonical, new ParsedView(canonical, reads));
                    views.TryAdd(StripSchema(canonical), new ParsedView(canonical, reads));
                }
            }
        }

        foreach (ParsedProcedure item in parsed)
        {
            if (catalog._procedures.ContainsKey(item.Name))
            {
                continue;
            }

            HashSet<string> reads = ExpandViews(item.Reads, views);
            HashSet<string> writes = ExpandViews(item.Writes, views);
            catalog._procedures[item.Name] = new SqlProcedure(item.Name, item.FilePath, item.Line, reads, writes, item.Calls);
        }

        return catalog;
    }

    /// <summary>
    /// Keeps a table name when scripts define that table, or when no script defines any table.
    /// </summary>
    public bool IsKnownTable(string name) => _tables.Count == 0 || _tables.ContainsKey(name);

    public SqlTable? FindTable(string name) => _tables.GetValueOrDefault(name);

    private void ReadTables(string path, string text)
    {
        foreach (Match match in CreateTable.Matches(text))
        {
            string? canonical = Canonical(match.Groups["name"].Value);
            if (canonical is null)
            {
                continue;
            }

            string name = StripSchema(canonical);
            if (!name.StartsWith('#') && !name.StartsWith('@'))
            {
                _tables.TryAdd(name, new SqlTable(name, path, text.AsSpan(0, match.Index).Count('\n') + 1));
            }
        }
    }

    private static int ScriptRank(string path)
    {
        string lower = path.Replace('\\', '/').ToLowerInvariant();
        return lower.Contains("migrat") || lower.Contains("dbscripts") || lower.Contains("upgrade") ? 1 : 0;
    }

    private static string Clean(string text)
    {
        string noBlock = BlockComment.Replace(text, match => Regex.Replace(match.Value, @"[^\r\n]", " "));
        string noLine = LineComment.Replace(noBlock, match => new string(' ', match.Length));
        return StringLiteral.Replace(noLine, match => "'" + Regex.Replace(match.Value[1..^1], @"[^\r\n]", " ") + "'");
    }

    private static string? Canonical(string raw)
    {
        string? normalized = NormalizeName(raw);
        if (normalized is null)
        {
            return null;
        }

        return normalized.Contains('.') ? normalized : "dbo." + normalized;
    }

    private static string StripSchema(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 ? name : name[(dot + 1)..];
    }

    /// <summary>Finds static EXEC calls to other procedures. Names that start with sp_, xp_ or sys. are skipped.</summary>
    private static HashSet<string> ReadCalls(string body, string self)
    {
        HashSet<string> calls = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ExecCall.Matches(body))
        {
            string? canonical = Canonical(match.Groups["name"].Value);
            if (canonical is null || canonical.Equals(self, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string name = StripSchema(canonical);
            if (name.StartsWith('@') || name.StartsWith('#') || name.StartsWith("sp_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("xp_", StringComparison.OrdinalIgnoreCase)
                || canonical.StartsWith("sys.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            calls.Add(canonical);
        }

        return calls;
    }

    private static (HashSet<string> Reads, HashSet<string> Writes) ReadAccess(string body)
    {
        HashSet<string> ctes = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in CteName.Matches(body))
        {
            string? name = NormalizeName(match.Groups["name"].Value);
            if (name is not null)
            {
                ctes.Add(name);
            }
        }

        Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reads = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Source.Matches(body))
        {
            string? table = TableName(match.Groups["name"].Value, ctes);
            if (table is null)
            {
                continue;
            }

            string? alias = NormalizeName(match.Groups["alias"].Value);
            if (alias is not null && !NotAlias.Contains(alias))
            {
                aliases[alias] = table;
            }
        }

        foreach (Match match in FunctionSource.Matches(body))
        {
            string? function = TableName(match.Groups["name"].Value, ctes);
            if (function is not null)
            {
                reads.Add(FunctionMarker + function);
            }
        }

        HashSet<string> writes = new(StringComparer.OrdinalIgnoreCase);
        List<(int Start, int End)> writeSpans = [];
        foreach (Regex pattern in new[] { WriteInsert, WriteUpdate, WriteDelete, WriteMerge, WriteTruncate })
        {
            foreach (Match match in pattern.Matches(body))
            {
                string raw = match.Groups["name"].Value;
                string? alias = NormalizeName(raw);
                string? table = alias is not null && aliases.TryGetValue(alias, out string? real)
                    ? real
                    : TableName(raw, ctes);
                if (table is not null)
                {
                    writes.Add(table);
                    writeSpans.Add((match.Index, match.Index + match.Length));
                }
            }
        }

        foreach (Match match in Source.Matches(body))
        {
            if (writeSpans.Any(span => match.Index >= span.Start && match.Index < span.End))
            {
                continue;
            }

            string? table = TableName(match.Groups["name"].Value, ctes);
            if (table is not null)
            {
                reads.Add(table);
            }
        }

        return (reads, writes);
    }

    /// <summary>True when the last part of a name is in brackets or quotes. Such a name is never a keyword.</summary>
    private static bool IsQuoted(string raw)
    {
        string trimmed = raw.TrimEnd();
        return trimmed.EndsWith(']') || trimmed.EndsWith('"');
    }

    private static string? TableName(string raw, HashSet<string> ctes)
    {
        string? normalized = NormalizeName(raw);
        if (normalized is null)
        {
            return null;
        }

        string name = StripSchema(normalized);
        if (name.StartsWith('#') || name.StartsWith('@') || ctes.Contains(name)
            || normalized.StartsWith("sys.", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("INFORMATION_SCHEMA.", StringComparison.OrdinalIgnoreCase)
            || (!IsQuoted(raw) && NotAlias.Contains(name)))
        {
            return null;
        }

        return name;
    }

    private static HashSet<string> ExpandViews(HashSet<string> names, Dictionary<string, ParsedView> views)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            Expand(name, views, result, 0);
        }

        return result;
    }

    private static void Expand(string name, Dictionary<string, ParsedView> views, HashSet<string> result, int depth)
    {
        if (name.StartsWith(FunctionMarker, StringComparison.Ordinal))
        {
            /* A function is kept only when a script defines it. Built-in functions such as OPENJSON are dropped. */
            if (depth < 4 && views.TryGetValue(name[FunctionMarker.Length..], out ParsedView? function))
            {
                foreach (string inner in function.Reads)
                {
                    Expand(inner, views, result, depth + 1);
                }
            }

            return;
        }

        if (depth < 4 && views.TryGetValue(name, out ParsedView? view))
        {
            foreach (string inner in view.Reads)
            {
                Expand(inner, views, result, depth + 1);
            }

            return;
        }

        result.Add(name);
    }

    private sealed record ParsedProcedure(string Name, string FilePath, int Line, HashSet<string> Reads, HashSet<string> Writes, HashSet<string> Calls);

    private sealed record ParsedView(string Name, HashSet<string> Reads);
}
