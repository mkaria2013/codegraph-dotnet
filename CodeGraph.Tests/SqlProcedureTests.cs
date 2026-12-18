using CodeGraph.Extractor;
using Xunit;

namespace CodeGraph.Tests;

public class SqlProcedureTests
{
    private static SqlCatalog Parse(params (string Path, string Text)[] files) => SqlCatalog.Parse(files);

    private const string UserProcedures = """
        -- CREATE PROCEDURE [dbo].[Commented_Out] AS SELECT 1
        CREATE PROCEDURE [dbo].[User_ReadById]
            @Id UNIQUEIDENTIFIER
        AS
        BEGIN
            SET NOCOUNT ON
            SELECT * FROM [dbo].[UserView] WHERE [Id] = @Id
        END
        GO
        CREATE OR ALTER PROCEDURE [dbo].[User_Update]
            @Id UNIQUEIDENTIFIER
        AS
        BEGIN
            UPDATE u
            SET u.[Name] = 'FROM Fake'
            FROM [dbo].[User] AS u
            INNER JOIN [dbo].[Organization] o ON o.[Id] = u.[OrganizationId]
            INSERT INTO [dbo].[AuditLog] ([Id]) VALUES (@Id)
            DELETE FROM #Temp
            DELETE FROM [dbo].[Session] WHERE [UserId] = @Id
            ;WITH Recent AS (SELECT * FROM [dbo].[Login])
            SELECT * FROM Recent
        END
        """;

    private const string Tables = """
        CREATE TABLE [dbo].[User] ([Id] UNIQUEIDENTIFIER NOT NULL, FOREIGN KEY ([X]) REFERENCES [dbo].[Organization] ON DELETE CASCADE ON UPDATE CASCADE);
        CREATE TABLE [dbo].[Organization] ([Id] UNIQUEIDENTIFIER NOT NULL);
        CREATE TABLE [dbo].[AuditLog] ([Id] UNIQUEIDENTIFIER NOT NULL);
        CREATE TABLE [dbo].[Session] ([Id] UNIQUEIDENTIFIER NOT NULL);
        CREATE TABLE [dbo].[Login] ([Id] UNIQUEIDENTIFIER NOT NULL);
        CREATE VIEW [dbo].[UserView] AS SELECT * FROM [dbo].[User];
        """;

    [Fact]
    public void Finds_create_and_create_or_alter_procedures_and_ignores_comments()
    {
        SqlCatalog catalog = Parse(("a.sql", UserProcedures));

        Assert.Equal(["dbo.User_ReadById", "dbo.User_Update"], catalog.Procedures.Select(item => item.Name).Order());
        Assert.Null(catalog.ResolveProcedure("Commented_Out"));
    }

    [Fact]
    public void Reads_and_writes_follow_from_join_insert_update_delete()
    {
        SqlCatalog catalog = Parse(("a.sql", UserProcedures), ("t.sql", Tables));
        SqlProcedure update = catalog.Procedures.Single(item => item.Name == "dbo.User_Update");

        Assert.Equal(["AuditLog", "Session", "User"], update.Writes.Order());
        Assert.Contains("Organization", update.Reads);
        Assert.Contains("Login", update.Reads);
        Assert.DoesNotContain("Recent", update.Reads);
        Assert.DoesNotContain("Fake", update.Reads);
        Assert.DoesNotContain("#Temp", update.Writes);
        Assert.DoesNotContain("u", update.Writes);
        Assert.DoesNotContain("Session", update.Reads);
    }

    [Fact]
    public void A_view_read_becomes_a_read_of_its_tables()
    {
        SqlCatalog catalog = Parse(("a.sql", UserProcedures), ("t.sql", Tables));
        SqlProcedure read = catalog.Procedures.Single(item => item.Name == "dbo.User_ReadById");

        Assert.Equal(["User"], read.Reads);
        Assert.Empty(read.Writes);
    }

    [Fact]
    public void On_delete_cascade_in_a_table_script_is_not_a_write()
    {
        SqlCatalog catalog = Parse(("t.sql", Tables + "\nCREATE PROCEDURE dbo.P AS SELECT 1 FROM dbo.User"));

        Assert.Equal(["User"], catalog.Procedures.Single().Reads);
        Assert.Equal(5, catalog.Tables.Count);
    }

    [Fact]
    public void Name_without_schema_matches_dbo_and_brackets_and_case_do_not_matter()
    {
        SqlCatalog catalog = Parse(("a.sql", UserProcedures));

        Assert.Equal("dbo.User_ReadById", catalog.ResolveProcedure("[dbo].[User_ReadById]"));
        Assert.Equal("dbo.User_ReadById", catalog.ResolveProcedure("user_readbyid"));
        Assert.Equal("dbo.User_ReadById", catalog.ResolveProcedure("[MyDb].[dbo].[User_ReadById]"));
        Assert.Null(catalog.ResolveProcedure("select 1"));
        Assert.Null(catalog.ResolveProcedure("other.User_ReadById"));
    }

    [Fact]
    public void A_migration_script_does_not_replace_the_main_definition()
    {
        SqlCatalog catalog = Parse
        (
            ("util/Migrator/DbScripts/2024_Update.sql", "CREATE OR ALTER PROCEDURE [dbo].[P] AS SELECT * FROM Old"),
            ("src/Sql/dbo/Stored Procedures/P.sql", "CREATE PROCEDURE [dbo].[P] AS SELECT * FROM Fresh")
        );

        Assert.Equal(["Fresh"], catalog.Procedures.Single().Reads);
    }

    [Fact]
    public void Scan_reads_sql_files_and_skips_bin_obj_and_node_modules()
    {
        string root = Path.Combine(Path.GetTempPath(), "cg-sql-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "db"));
            Directory.CreateDirectory(Path.Combine(root, "obj"));
            Directory.CreateDirectory(Path.Combine(root, "node_modules", "x"));
            File.WriteAllText(Path.Combine(root, "db", "a.sql"), "CREATE PROCEDURE [dbo].[Good] AS SELECT 1");
            File.WriteAllText(Path.Combine(root, "obj", "b.sql"), "CREATE PROCEDURE [dbo].[InObj] AS SELECT 1");
            File.WriteAllText(Path.Combine(root, "node_modules", "x", "c.sql"), "CREATE PROCEDURE [dbo].[InModules] AS SELECT 1");

            SqlCatalog catalog = SqlCatalog.Scan(root);

            Assert.Equal(["dbo.Good"], catalog.Procedures.Select(item => item.Name));
            Assert.Equal(1, catalog.FileCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
