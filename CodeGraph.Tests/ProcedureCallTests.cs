using CodeGraph.Extractor;
using Xunit;

namespace CodeGraph.Tests;

public class ProcedureCallTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using System.Data;
        using System.Threading.Tasks;

        public static class Dapper
        {
            public static Task<IEnumerable<T>> QueryAsync<T>(this IDbConnection c, string sql, object? p = null, CommandType? commandType = null) => null!;
            public static Task<int> ExecuteAsync(this IDbConnection c, string sql, object? p = null, CommandType? commandType = null) => null!;
        }

        public class Entity { }
        public class Org : Entity { }
        public class Cipher : Entity { }

        """;

    private static SqlCatalog Catalog(params string[] names) =>
        SqlCatalog.Parse(names.Select((name, index) => ($"{index}.sql", $"CREATE PROCEDURE {name} AS SELECT 1")));

    [Fact]
    public void Literal_with_stored_procedure_type_is_found_even_when_no_script_defines_it()
    {
        IReadOnlyList<string> found = ProcedureCallFinder.FindInSource(Header + """
            public class Repo
            {
                public Task Run(IDbConnection c) =>
                    c.ExecuteAsync("[dbo].[OrganizationUser_ReadByIds]", new { }, commandType: CommandType.StoredProcedure);
            }
            """);

        Assert.Contains("Repo.Run|dbo.OrganizationUser_ReadByIds|strong", found);
    }

    [Fact]
    public void Literal_without_stored_procedure_type_counts_only_when_a_script_defines_it()
    {
        string source = Header + """
            public class Repo
            {
                public Task Known(IDbConnection c) => c.QueryAsync<Entity>("[dbo].[Org_ReadById]");
                public Task Text(IDbConnection c) => c.QueryAsync<Entity>("select * from Org");
            }
            """;

        IReadOnlyList<string> found = ProcedureCallFinder.FindInSource(source, Catalog("[dbo].[Org_ReadById]"));

        Assert.Contains("Repo.Known|dbo.Org_ReadById|weak", found);
        Assert.DoesNotContain(found, item => item.StartsWith("Repo.Text|", StringComparison.Ordinal));
    }

    [Fact]
    public void Interpolation_uses_a_constant_property_and_the_type_argument_of_the_base_class()
    {
        string source = Header + """
            public abstract class Base<T> where T : Entity
            {
                protected string Schema { get; private set; } = "dbo";
                protected string Table { get; private set; } = typeof(T).Name;

                public virtual Task Get(IDbConnection c) =>
                    c.QueryAsync<T>($"[{Schema}].[{Table}_ReadById]", new { }, commandType: CommandType.StoredProcedure);
            }

            public class OrgRepo : Base<Org>
            {
                public Task Many(IDbConnection c) =>
                    c.QueryAsync<Org>($"[{Schema}].[{Table}_ReadManyByIds]", new { }, commandType: CommandType.StoredProcedure);
                public Task Fixed(IDbConnection c) =>
                    c.ExecuteAsync($"[{Schema}].[Org_Delete]", new { }, commandType: CommandType.StoredProcedure);
            }

            public class CipherRepo : Base<Cipher> { }
            """;
        IReadOnlyList<string> found = ProcedureCallFinder.FindInSource
        (
            source,
            Catalog("[dbo].[Org_ReadById]", "[dbo].[Cipher_ReadById]", "[dbo].[Org_ReadManyByIds]", "[dbo].[Org_Delete]", "[dbo].[Other_ReadById]")
        );

        Assert.Contains("OrgRepo.Many|dbo.Org_ReadManyByIds|strong", found);
        Assert.Contains("OrgRepo.Fixed|dbo.Org_Delete|strong", found);
        Assert.Contains("Base.Get|dbo.Org_ReadById|strong", found);
        Assert.Contains("Base.Get|dbo.Cipher_ReadById|strong", found);
        Assert.DoesNotContain("Base.Get|dbo.Other_ReadById|strong", found);
        Assert.Contains("unresolved|0", found);
    }

    [Fact]
    public void Name_from_a_parameter_is_counted_as_unresolved_and_adds_no_call()
    {
        IReadOnlyList<string> found = ProcedureCallFinder.FindInSource(Header + """
            public class Repo
            {
                public Task Run(IDbConnection c, string name) =>
                    c.ExecuteAsync($"[dbo].[{name}_Create]", new { }, commandType: CommandType.StoredProcedure);
            }
            """);

        Assert.Equal(["unresolved|1"], found);
    }

    [Fact]
    public void Sql_command_with_stored_procedure_type_is_found()
    {
        IReadOnlyList<string> found = ProcedureCallFinder.FindInSource("""
            using System.Data;
            public class SqlCommand { public SqlCommand(string text) { } public CommandType CommandType { get; set; } public string CommandText { get; set; } = ""; }
            public class Repo
            {
                public void A() { var cmd = new SqlCommand("dbo.Proc_A"); cmd.CommandType = CommandType.StoredProcedure; }
                public void B() { var cmd = new SqlCommand("select 1"); }
                public void C() { var cmd = new SqlCommand("x"); cmd.CommandText = "dbo.Proc_C"; cmd.CommandType = CommandType.StoredProcedure; }
            }
            """);

        Assert.Contains("Repo.A|dbo.Proc_A|strong", found);
        Assert.Contains("Repo.C|dbo.Proc_C|strong", found);
        Assert.DoesNotContain(found, item => item.StartsWith("Repo.B|", StringComparison.Ordinal));
    }

    [Fact]
    public void Property_declared_in_another_project_does_not_break_the_scan()
    {
        string[] paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        Microsoft.CodeAnalysis.MetadataReference[] references = paths
            .Select(path => (Microsoft.CodeAnalysis.MetadataReference)Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path))
            .ToArray();
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation library = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create
        (
            "lib",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class Base { protected string Table { get; } = \"Org\"; }")],
            references,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)
        );
        Microsoft.CodeAnalysis.SyntaxTree tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(Header + """
            public class Repo : Base
            {
                public Task Run(IDbConnection c) =>
                    c.ExecuteAsync($"[dbo].[{Table}_Create]", new { }, commandType: CommandType.StoredProcedure);
            }
            """);
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation app = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create
        (
            "app",
            [tree],
            references.Append(library.ToMetadataReference()),
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)
        );
        Microsoft.CodeAnalysis.SemanticModel model = app.GetSemanticModel(tree);
        Microsoft.CodeAnalysis.SyntaxNode body = tree.GetRoot()
            .DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single(item => item.Identifier.Text == "Run")
            .ExpressionBody!;

        ProcedureCallContext context = new();
        List<ProcedureCall> calls = ProcedureCallFinder.Read(model, body, context, CancellationToken.None).ToList();

        Assert.Empty(calls);
        Assert.Equal(1, context.Unresolved);
    }
}
