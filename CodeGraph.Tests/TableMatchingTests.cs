using CodeGraph.Extractor;
using CodeGraph.Shared;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CodeGraph.Tests;

public class TableMatchingTests
{
    private const string Source = """
        using System.Linq;
        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext { }
            public class DbSet<T> where T : class { }
        }
        namespace Shop
        {
            using Microsoft.EntityFrameworkCore;
            public class Group { }
            public class Category { }
            public class Box { }
            public class ShopContext : DbContext
            {
                public DbSet<Group> Groups { get; set; } = null!;
                public DbSet<Category> Categories { get; set; } = null!;
                public DbSet<Box> Crates { get; set; } = null!;
            }
        }
        """;

    private static readonly (string Path, string Text)[] Scripts =
    [
        ("Tables/Group.sql", "CREATE TABLE [dbo].[Group] ([Id] INT)"),
        ("Tables/Category.sql", "CREATE TABLE [dbo].[Category] ([Id] INT)"),
        ("Tables/Box.sql", "CREATE TABLE [dbo].[Box] ([Id] INT)"),
        ("Views/GroupView.sql", "CREATE VIEW [dbo].[GroupView] AS SELECT * FROM [dbo].[Group]"),
        (
            "Stored Procedures/Group_DeleteById.sql",
            "CREATE PROCEDURE [dbo].[Group_DeleteById] @Id INT AS BEGIN SELECT TOP 1 [Id] FROM [dbo].[Group] WHERE [Id] = @Id; EXEC [dbo].[User_Bump] @Id; EXEC sp_executesql N'x'; DELETE FROM [dbo].[Group] WHERE [Id] = @Id; END"
        ),
        ("Stored Procedures/Group_ReadById.sql", "CREATE PROCEDURE [dbo].[Group_ReadById] @Id INT AS SELECT * FROM [dbo].[GroupView] WHERE [Id] = @Id"),
        ("Stored Procedures/User_Bump.sql", "CREATE PROCEDURE [dbo].[User_Bump] @Id INT AS SELECT 1"),
        ("Stored Procedures/Category_Read.sql", "CREATE PROCEDURE [dbo].[Category_Read] AS SELECT * FROM [dbo].[Category]"),
        ("Stored Procedures/Box_Read.sql", "CREATE PROCEDURE [dbo].[Box_Read] AS SELECT * FROM [dbo].[Box]")
    ];

    private static ExtractionResult Run()
    {
        string[] paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        using AdhocWorkspace workspace = new();
        ProjectInfo info = ProjectInfo.Create
        (
            ProjectId.CreateNewId(),
            VersionStamp.Create(),
            "Shop",
            "Shop",
            LanguageNames.CSharp,
            filePath: "/src/Shop.csproj",
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            metadataReferences: paths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
        );
        Project project = workspace.AddProject(info)
            .AddDocument("Code.cs", SourceText.From(Source), filePath: "/src/Code.cs").Project;
        RoslynGraphExtractor extractor = new
        (
            Options.Create(new CodeGraphOptions { SolutionPath = "/src/Shop.sln" }),
            NullLogger<RoslynGraphExtractor>.Instance
        );
        return extractor.ExtractLoadedAsync(project.Solution, SqlCatalog.Parse(Scripts), CancellationToken.None).GetAwaiter().GetResult();
    }

    [Fact]
    public void Table_named_like_a_keyword_in_brackets_is_read_and_written()
    {
        SqlCatalog catalog = SqlCatalog.Parse(Scripts);
        SqlProcedure procedure = catalog.Procedures.Single(item => item.Name == "dbo.Group_DeleteById");

        Assert.Contains("Group", procedure.Reads);
        Assert.Contains("Group", procedure.Writes);
    }

    [Fact]
    public void View_is_expanded_to_its_table()
    {
        SqlCatalog catalog = SqlCatalog.Parse(Scripts);

        Assert.Contains("Group", catalog.Procedures.Single(item => item.Name == "dbo.Group_ReadById").Reads);
    }

    [Fact]
    public void Static_exec_is_a_call_and_dynamic_or_system_exec_is_not()
    {
        SqlCatalog catalog = SqlCatalog.Parse(Scripts);

        Assert.Equal(["dbo.User_Bump"], catalog.Procedures.Single(item => item.Name == "dbo.Group_DeleteById").Calls);
    }

    [Fact]
    public void Unquoted_keyword_is_still_not_a_table()
    {
        SqlCatalog catalog = SqlCatalog.Parse([("a.sql", "CREATE PROCEDURE [dbo].[P] AS SELECT * FROM T GROUP BY X")]);

        Assert.Equal(["T"], catalog.Procedures.Single().Reads);
    }

    [Fact]
    public void Sql_table_names_match_the_ef_table_by_class_name_and_plural_without_a_duplicate_node()
    {
        ExtractionResult result = Run();

        Assert.DoesNotContain(result.Nodes, node => node.MethodId is "table:Group" or "table:Category" or "table:Box");
        Assert.Contains(new CodeEdge("db:proc:dbo.Group_DeleteById", "table:Groups", "reads"), result.Edges);
        Assert.Contains(new CodeEdge("db:proc:dbo.Group_DeleteById", "table:Groups", "writes"), result.Edges);
        Assert.Contains(new CodeEdge("db:proc:dbo.Group_ReadById", "table:Groups", "reads"), result.Edges);
        Assert.Contains(new CodeEdge("db:proc:dbo.Category_Read", "table:Categories", "reads"), result.Edges);
        Assert.Contains(new CodeEdge("db:proc:dbo.Box_Read", "table:Crates", "reads"), result.Edges);
    }

    [Fact]
    public void Procedure_gets_an_executes_edge_to_the_procedure_it_runs()
    {
        ExtractionResult result = Run();

        Assert.Contains(new CodeEdge("db:proc:dbo.Group_DeleteById", "db:proc:dbo.User_Bump", "executes"), result.Edges);
        Assert.DoesNotContain(result.Edges, edge => edge.CalleeId.Contains("sp_executesql", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Temp_table_inside_a_procedure_does_not_cut_the_procedure_body()
    {
        SqlCatalog catalog = SqlCatalog.Parse
        ([
            ("Tables/Cipher.sql", "CREATE TABLE [dbo].[Cipher] ([Id] INT)"),
            (
                "p.sql",
                "CREATE PROCEDURE [dbo].[Cipher_Archive] AS BEGIN CREATE TABLE #Temp ([Id] INT) INSERT INTO #Temp SELECT [Id] FROM [dbo].[Cipher] UPDATE [dbo].[Cipher] SET [X] = 1 DROP TABLE #Temp END"
            )
        ]);
        SqlProcedure procedure = catalog.Procedures.Single();

        Assert.Equal(["Cipher"], procedure.Reads);
        Assert.Equal(["Cipher"], procedure.Writes);
    }

    [Fact]
    public void Table_valued_function_used_as_a_source_is_expanded_to_its_tables_and_built_in_functions_are_not()
    {
        SqlCatalog catalog = SqlCatalog.Parse
        ([
            ("Tables/Cipher.sql", "CREATE TABLE [dbo].[Cipher] ([Id] INT)"),
            ("Functions/F.sql", "CREATE FUNCTION [dbo].[UserCipherDetails](@UserId INT) RETURNS TABLE AS RETURN SELECT * FROM [dbo].[Cipher]"),
            ("p.sql", "CREATE PROCEDURE [dbo].[P] AS SELECT * FROM [dbo].[UserCipherDetails](@u) UNION SELECT value FROM OPENJSON(@j)")
        ]);

        Assert.Equal(["Cipher"], catalog.Procedures.Single().Reads);
    }
}
