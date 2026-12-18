using CodeGraph.Extractor;
using CodeGraph.Extractor.Publish;
using Xunit;

namespace CodeGraph.Tests;

public class LoadAndFilterTests
{
    private static string NewFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "cg-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public void Slnx_file_lists_csharp_projects_and_skips_other_project_types()
    {
        string root = NewFolder();
        try
        {
            string slnx = Path.Combine(root, "App.slnx");
            File.WriteAllText(slnx, """
                <Solution>
                  <Folder Name="/src/">
                    <Project Path="src/Api/Api.csproj" />
                    <Project Path="src\Core\Core.csproj" />
                    <Project Path="src/Sql/Sql.sqlproj" />
                  </Folder>
                  <Project Path="Tool/Tool.csproj" />
                </Solution>
                """);

            IReadOnlyList<(string Name, string Path)> projects = SolutionProjectList.Read(slnx);

            Assert.Equal(["Api", "Core", "Tool"], projects.Select(item => item.Name));
            Assert.All(projects, item => Assert.True(Path.IsPathRooted(item.Path)));
            Assert.EndsWith(Path.Combine("src", "Core", "Core.csproj"), projects[1].Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Classic_loader_reads_projects_from_a_slnx_file()
    {
        string root = NewFolder();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Lib"));
            File.WriteAllText(Path.Combine(root, "Lib", "Lib.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(root, "Lib", "A.cs"), "namespace Lib { public class A { public void M() { } } }");
            string slnx = Path.Combine(root, "App.slnx");
            File.WriteAllText(slnx, "<Solution><Project Path=\"Lib/Lib.csproj\" /></Solution>");

            using Microsoft.CodeAnalysis.AdhocWorkspace workspace = new();
            Microsoft.CodeAnalysis.Solution solution = ClassicSolutionLoader.Load(workspace, slnx);

            Microsoft.CodeAnalysis.Project project = Assert.Single(solution.Projects);
            Assert.Equal("Lib", project.Name);
            Assert.Single(project.Documents);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Summary_counts_loaded_projects_and_groups_the_reasons()
    {
        string[] listed = ["/r/A.csproj", "/r/B.csproj", "/r/C.csproj", "/r/D.csproj", "/r/E.csproj"];
        Dictionary<string, string> reasons = new(StringComparer.OrdinalIgnoreCase)
        {
            [Path.GetFullPath("/r/B.csproj")] = "requires .NET 10 SDK",
            [Path.GetFullPath("/r/C.csproj")] = "requires .NET 10 SDK",
            [Path.GetFullPath("/r/D.csproj")] = "NuGet restore missing or failed"
        };

        ProjectLoadSummary summary = ProjectLoadSummary.Build(listed, [Path.GetFullPath("/r/A.csproj"), Path.GetFullPath("/r/E.csproj")], reasons);

        Assert.Equal("Loaded 2 of 5 projects", summary.Line);
        Assert.Equal(3, summary.Failed);
        Assert.True(summary.TooManyFailures);
        Assert.Equal(("requires .NET 10 SDK", 2), summary.Reasons[0]);
        Assert.StartsWith("requires .NET 10 SDK (2)", summary.TopReasons());
    }

    [Fact]
    public void Twenty_percent_failures_is_still_accepted_and_more_is_not()
    {
        string[] listed = Enumerable.Range(1, 10).Select(index => $"/r/P{index}.csproj").ToArray();
        IEnumerable<string> Loaded(int count) => listed.Take(count).Select(Path.GetFullPath);
        Dictionary<string, string> none = [];

        Assert.False(ProjectLoadSummary.Build(listed, Loaded(8), none).TooManyFailures);
        Assert.True(ProjectLoadSummary.Build(listed, Loaded(7), none).TooManyFailures);
        Assert.False(ProjectLoadSummary.Build([], [], none).TooManyFailures);
    }

    [Fact]
    public void Classify_names_sdk_and_package_problems_and_ignores_non_csharp_projects()
    {
        Assert.Equal
        (
            "requires .NET 10 SDK",
            ProjectLoadSummary.Classify("Msbuild failed when processing the file 'x.csproj' with message: error NETSDK1045: The current .NET SDK does not support targeting .NET 10.0.")
        );
        Assert.Equal
        (
            "package needs a newer .NET (NU1202)",
            ProjectLoadSummary.Classify("error NU1202: Package Foo 2.0 is not compatible with net9.0 (.NETCoreApp,Version=v9.0). Package Foo supports: net10.0")
        );
        Assert.Equal("The project file could not be loaded", ProjectLoadSummary.Classify("Msbuild failed when processing the file 'C:\\r\\B.csproj' with message: The project file could not be loaded. The 'Target' start tag on line 1 does not match."));
        Assert.Null(ProjectLoadSummary.Classify("Cannot open project 'Sql.sqlproj' because the file extension '.sqlproj' is not associated with a language."));
    }

    [Fact]
    public void Too_many_failures_message_names_the_flag_and_the_top_reason()
    {
        ProjectLoadSummary summary = new(10, 3, [("requires .NET 10 SDK", 7)]);

        string message = new PartialLoadException(summary).Message;

        Assert.Contains("Loaded 3 of 10 projects", message);
        Assert.Contains("requires .NET 10 SDK (7)", message);
        Assert.Contains("--allow-partial", message);
    }

    [Fact]
    public void Quality_summary_counts_routes_tables_procedures_and_database_edges()
    {
        GraphNodeDto Node(string id, string layer, string kind, string? route = null) =>
            new(id, id, id, "", layer, kind, "", null, null, route, null, null, "h");
        PublishGraph graph = new
        (
            new GraphMetaDto("p", "s", "x.sln", "ref", "now", "tool", new GraphCountsDto(4, 3, 0)),
            [Node("a", "Api", "Method", "GET /a"), Node("t", "Table", "Table"), Node("p", "Procedure", "Procedure"), Node("b", "Api", "Method")],
            [new GraphEdgeDto("a", "p", "executes"), new GraphEdgeDto("p", "t", "reads"), new GraphEdgeDto("a", "t", "writes")],
            []
        );

        string line = GraphPublisher.QualitySummary(graph);

        Assert.Equal("Quality: 1 routes, 1 tables, 1 procedures, 1 executes edges, 1 reads edges, 1 writes edges.", line);
    }

    [Fact]
    public void Layer_rules_do_not_map_the_singular_controller_namespace_to_the_controller_layer()
    {
        Assert.NotEqual("Controller", LayerRules.Infer("MediaBrowser.Controller", "Entities/BaseItem.cs", "MediaBrowser.Controller.Entities", "BaseItem"));
        Assert.NotEqual("Controller", LayerRules.Infer("MediaBrowser.Controller", "IUserManagerBase.cs", "MediaBrowser.Controller", "ILibrary"));
        Assert.Equal("Controller", LayerRules.Infer("Web", "Controllers/HomeHelper.cs", "Web.Controllers", "HomeHelper"));
        Assert.Equal("Controller", LayerRules.Infer("Web", "Home.cs", "Web", "Home", isController: true));
        Assert.Equal("Controller", LayerRules.Infer("Web", "Home.cs", "Web", "HomeController"));
    }

    [Theory]
    [InlineData("/src/Web/wwwroot/lib_npm/moment/moment.js", false)]
    [InlineData("/src/Web/wwwroot/lib/jquery/jquery.js", false)]
    [InlineData("/src/Web/wwwroot/libs/x.js", false)]
    [InlineData("/src/Web/wwwroot/node_modules/x/y.js", false)]
    [InlineData("/src/Web/wwwroot/vendor/x.js", false)]
    [InlineData("/src/Web/wwwroot/js/app.min.js", false)]
    [InlineData("/src/Web/wwwroot/js/app.js", true)]
    [InlineData("/src/Web/wwwroot/js/library-card.js", true)]
    [InlineData("/lib/home/src/Web/wwwroot/js/site.js", true)]
    public void Vendor_scripts_are_skipped_and_first_party_scripts_are_kept(string path, bool expected)
    {
        Assert.Equal(expected, JsFunctionExtractor.IsFirstPartyScript(path));
    }

    [Fact]
    public void Script_over_200_kb_is_skipped()
    {
        string root = NewFolder();
        try
        {
            string folder = Path.Combine(root, "wwwroot", "js");
            Directory.CreateDirectory(folder);
            string big = Path.Combine(folder, "big.js");
            File.WriteAllText(big, new string('a', 201 * 1024));
            string small = Path.Combine(folder, "small.js");
            File.WriteAllText(small, "var a = 1;");

            Assert.False(JsFunctionExtractor.IsFirstPartyScript(big));
            Assert.True(JsFunctionExtractor.IsFirstPartyScript(small));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
