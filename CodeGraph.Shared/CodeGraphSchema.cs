using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace CodeGraph.Shared;

/// <summary>
/// Creates the CodeGraph database from the embedded SQL scripts.
/// </summary>
public static class CodeGraphSchema
{
    private static readonly Regex BatchSeparator = new
    (
        @"^\s*GO\s*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    /// <summary>
    /// Ensures the catalog exists, then runs create and alter on that database.
    /// </summary>
    public static async Task ApplyAsync(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("A SQL connection string is required.");
        }

        await EnsureDatabaseAsync(connectionString);
        await ExecuteResourceAsync(connectionString, "CodeGraph.Shared.CreateCodeGraph.sql");
        await ExecuteResourceAsync(connectionString, "CodeGraph.Shared.AlterCodeGraph.sql");
    }

    /// <summary>
    /// Creates the Initial Catalog when the login can reach master and the database is missing.
    /// </summary>
    private static async Task EnsureDatabaseAsync(string connectionString)
    {
        SqlConnectionStringBuilder builder = new(connectionString);
        string database = builder.InitialCatalog;
        if (string.IsNullOrWhiteSpace(database))
        {
            throw new InvalidOperationException("The connection string must include Initial Catalog.");
        }

        builder.InitialCatalog = "master";
        await using SqlConnection connection = new(builder.ConnectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync
        (
            """
            IF DB_ID(@DatabaseName) IS NULL
            BEGIN
                DECLARE @Sql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@DatabaseName) + N';';
                EXEC sys.sp_executesql @Sql;
            END
            """,
            new { DatabaseName = database }
        );
    }

    /// <summary>
    /// Writes the connection string and product id beside the executable.
    /// The encryption key is not written.
    /// </summary>
    public static async Task WriteConnectionFileAsync(string directory, string connectionString, string productId)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("The output directory is required.");
        }

        Directory.CreateDirectory(directory);
        var document = new
        {
            CodeGraph = new
            {
                ConnectionString = connectionString,
                ProductId = string.IsNullOrWhiteSpace(productId) ? "default" : productId
            }
        };
        string json = JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
        string path = Path.Combine(directory, "appsettings.Local.json");
        await File.WriteAllTextAsync(path, json);
    }

    /// <summary>
    /// Splits a SQL script on GO batch separators.
    /// </summary>
    public static IReadOnlyList<string> SplitBatches(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return [];
        }

        return BatchSeparator
            .Split(script)
            .Select(batch => batch.Trim())
            .Where(batch => batch.Length > 0)
            .ToList();
    }

    private static async Task ExecuteResourceAsync(string connectionString, string resourceName)
    {
        Assembly assembly = typeof(CodeGraphSchema).Assembly;
        await using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new InvalidOperationException($"CodeGraph SQL resource {resourceName} is missing.");
        }

        using StreamReader reader = new(stream);
        string script = await reader.ReadToEndAsync();
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync();
        foreach (string batch in SplitBatches(script))
        {
            await connection.ExecuteAsync(batch);
        }
    }
}
