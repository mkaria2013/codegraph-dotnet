using CodeGraph.Extractor;
using CodeGraph.Shared;
using Xunit;

namespace CodeGraph.Tests;

public class DbGraphTests
{
    private const string RepositorySource = """
        using Acme.Modal.Constants;

        namespace Acme.Modal.Constants
        {
            public static class StoredProcedures
            {
                public const string GetContracts = "WP6_GetContracts";
            }
        }

        public class ContractRepository
        {
            public void Load()
            {
                string name = StoredProcedures.GetContracts;
                string other = "not a procedure";
            }
        }
        """;

    [Fact]
    public void Sample_repository_produces_one_executes_edge()
    {
        IReadOnlyList<string> names = DatabaseCallFinder.FindInSource(RepositorySource);

        Assert.Single(names);
        CodeEdge edge = new("ContractRepository.Load()", DbGraph.ProcedureId(names[0]), "executes");
        Assert.Equal("executes", edge.EdgeType);
        Assert.Equal("db:proc:WP6_GetContracts", edge.CalleeId);
    }

    [Fact]
    public void Unknown_export_version_is_rejected()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"version":99,"procedures":[],"tables":[],"uses":[],"joins":[]}""");
            bool loaded = DbGraph.TryLoad(path, out DbGraphFile? file, out string? error);
            Assert.False(loaded);
            Assert.Null(file);
            Assert.Contains("not supported", error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Table_lookup_ignores_case_and_reports_unknown_tables()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"version":1,"procedures":[],"tables":[{"name":"Contractor_Package","column_count":4}],"uses":[],"joins":[]}""");
            Assert.Equal("Contractor_Package", DbGraph.FindTable(path, "contractor_package"));
            Assert.Null(DbGraph.FindTable(path, "No_Such_Table"));
            Assert.Null(DbGraph.FindTable(null, "Contractor_Package"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Missing_export_does_not_count_as_imported()
    {
        (bool imported, string? generatedAt, string? warning) = DbGraph.Status(enabled: true, path: null);
        Assert.False(imported);
        Assert.Null(generatedAt);
        Assert.Null(warning);
        (imported, _, _) = DbGraph.Status(enabled: false, path: "codegraph_db.json");
        Assert.False(imported);
    }

    [Fact]
    public void Import_keeps_called_procedures_and_their_joins()
    {
        DbGraphFile file = new()
        {
            Version = 1,
            Procedures =
            [
                new DbProcedure { Name = "WP6_GetContracts", Kind = "procedure" },
                new DbProcedure { Name = "WP6_Unused", Kind = "procedure" }
            ],
            Tables =
            [
                new DbTable { Name = "Contractor_Package", ColumnCount = 4 },
                new DbTable { Name = "Trade_package", ColumnCount = 2 },
                new DbTable { Name = "UnusedTable", ColumnCount = 1 }
            ],
            Uses =
            [
                new DbUse { Procedure = "WP6_GetContracts", Table = "Contractor_Package" },
                new DbUse { Procedure = "WP6_Unused", Table = "UnusedTable" }
            ],
            Joins =
            [
                new DbJoin
                {
                    FromTable = "Contractor_Package",
                    FromColumn = "TradePackageId",
                    ToTable = "Trade_package",
                    ToColumn = "TradePackageId",
                    SupportCount = 761,
                    Source = "procedure_sql"
                }
            ]
        };

        DbGraphSelection selection = DbGraph.SelectForCode
        (
            file,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "db:proc:WP6_GetContracts" }
        );

        Assert.Contains("WP6_Missing", DbGraph.SelectForCode
        (
            file,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "db:proc:WP6_Missing" }
        ).MissingProcedures);
        Assert.Equal(1, selection.UnusedProcedures);
        Assert.Contains(selection.Nodes, node => node.MethodId == "db:table:Contractor_Package");
        Assert.Contains(selection.Nodes, node => node.MethodId == "db:table:Trade_package");
        Assert.DoesNotContain(selection.Nodes, node => node.Name == "UnusedTable");
        CodeNode package = selection.Nodes.Single(node => node.Name == "Contractor_Package");
        Assert.Contains("Contractor_Package.TradePackageId = Trade_package.TradePackageId (support 761", package.Summary);
        Assert.Contains(selection.Edges, edge => edge.EdgeType == "reads" && edge.CalleeId == "db:table:Contractor_Package");
        Assert.Contains(selection.Edges, edge => edge.EdgeType == "joins");
    }

    [Fact]
    public void Import_adds_writes_edges_and_keeps_write_only_tables()
    {
        DbGraphFile file = new()
        {
            Version = 1,
            Procedures = [new DbProcedure { Name = "WP6_CancelContract", Kind = "procedure" }],
            Tables = [new DbTable { Name = "Contractor_Package", ColumnCount = 4 }],
            Writes = [new DbUse { Procedure = "WP6_CancelContract", Table = "Contractor_Package" }]
        };

        DbGraphSelection selection = DbGraph.SelectForCode
        (
            file,
            new HashSet<string>(StringComparer.Ordinal) { "db:proc:WP6_CancelContract" }
        );

        Assert.Single(selection.Nodes, node => node.MethodId == "db:table:Contractor_Package");
        CodeEdge edge = Assert.Single(selection.Edges);
        Assert.Equal("writes", edge.EdgeType);
        Assert.Equal("db:proc:WP6_CancelContract", edge.CallerId);
    }

    [Fact]
    public void Import_uses_code_spelling_for_procedures_and_catalog_spelling_for_tables()
    {
        DbGraphFile file = new()
        {
            Version = 1,
            Procedures = [new DbProcedure { Name = "wp6_getcontracts", Kind = "procedure" }],
            Tables =
            [
                new DbTable { Name = "Contractor_Package", ColumnCount = 4 },
                new DbTable { Name = "Trade_package", ColumnCount = 2 }
            ],
            Uses = [new DbUse { Procedure = "wp6_getcontracts", Table = "contractor_package" }],
            Joins =
            [
                new DbJoin
                {
                    FromTable = "CONTRACTOR_PACKAGE",
                    FromColumn = "TradePackageId",
                    ToTable = "trade_package",
                    ToColumn = "TradePackageId",
                    SupportCount = 3,
                    Source = "procedure_sql"
                }
            ]
        };

        DbGraphSelection selection = DbGraph.SelectForCode
        (
            file,
            new HashSet<string>(StringComparer.Ordinal) { "db:proc:WP6_GetContracts" }
        );

        Assert.Empty(selection.MissingProcedures);
        Assert.Equal(0, selection.UnusedProcedures);
        Assert.Contains
        (
            selection.Edges,
            edge => edge.EdgeType == "reads"
                && edge.CallerId == "db:proc:WP6_GetContracts"
                && edge.CalleeId == "db:table:Contractor_Package"
        );
        Assert.Contains
        (
            selection.Edges,
            edge => edge.EdgeType == "joins"
                && edge.CallerId == "db:table:Contractor_Package"
                && edge.CalleeId == "db:table:Trade_package"
        );
        Assert.Equal(2, selection.Nodes.Count);
    }
}
