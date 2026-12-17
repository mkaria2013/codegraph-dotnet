using CodeGraph.Shared;
using Xunit;

namespace CodeGraph.Tests;

public class CodeGraphSearchTests
{
    [Fact]
    public void Partial_and_case_insensitive_name_matches()
    {
        CodeNode[] nodes = [Node("Payroll", "PayrollService")];

        Assert.Equal("Payroll", CodeGraphSearch.FindMethods(nodes, "roll").Single().Name);
        Assert.Equal("Payroll", CodeGraphSearch.FindMethods(nodes, "PAYROLL").Single().Name);
    }

    [Fact]
    public void Exact_name_sorts_ahead_of_partial_match()
    {
        CodeNode[] nodes =
        [
            Node("PayrollExtra", "Aaa"),
            Node("Payroll", "Zzz")
        ];

        Assert.Equal("Payroll", CodeGraphSearch.FindMethods(nodes, "Payroll")[0].Name);
    }

    [Fact]
    public void Route_matches_find_method_and_file_path_matches_only_feature_stack()
    {
        CodeNode route = Node("Other", "OtherClass", route: "/api/payroll");
        CodeNode file = Node("Plain", "PlainClass", methodId: "Acme.Plain()", file: "src/payroll.cs");
        CodeNode[] nodes = [route, file];

        Assert.Equal("Other", CodeGraphSearch.FindMethods(nodes, "api/payroll").Single().Name);
        Assert.Empty(CodeGraphSearch.FindMethods(nodes, "payroll.cs"));
        Assert.Contains(CodeGraphSearch.FindFeatureStack(nodes, "payroll.cs"), node => node.Name == "Plain");
    }

    [Fact]
    public void Feature_stack_orders_layers()
    {
        string[] layers = ["Widget", "Model", "Repository", "Manager", "Service", "Controller", "View", "Route", "Script"];
        CodeNode[] nodes = layers.Select(layer => Node("Shared", "Same", layer)).ToArray();

        string[] ordered = CodeGraphSearch.FindFeatureStack(nodes, "Shared").Select(node => node.Layer).ToArray();

        Assert.Equal(["Script", "Route", "View", "Controller", "Service", "Manager", "Repository", "Model", "Widget"], ordered);
    }

    [Fact]
    public void Caps_stay_at_50_and_80()
    {
        CodeNode[] methods = Enumerable.Range(0, 60).Select(index => Node($"Match{index:D3}", "A")).ToArray();
        CodeNode[] features = Enumerable.Range(0, 90).Select(index => Node($"Item{index:D3}", "A", "Script")).ToArray();

        IReadOnlyList<CodeNode> found = CodeGraphSearch.FindMethods(methods, "Match");
        IReadOnlyList<CodeNode> stack = CodeGraphSearch.FindFeatureStack(features, "Item");

        Assert.Equal(50, found.Count);
        Assert.Equal("Match000", found[0].Name);
        Assert.Equal("Match049", found[^1].Name);
        Assert.DoesNotContain(found, node => node.Name == "Match050");
        Assert.Equal(80, stack.Count);
        Assert.DoesNotContain(stack, node => node.Name == "Item080");
    }

    [Fact]
    public void Unknown_query_is_empty_and_wildcards_are_literal()
    {
        CodeNode[] nodes =
        [
            Node("100%", "Rates"),
            Node("1000", "Rates"),
            Node("A_B", "Codes"),
            Node("AXB", "Codes"),
            Node("List[0]", "Codes")
        ];

        Assert.Empty(CodeGraphSearch.FindMethods(nodes, "no-such-xyz"));
        Assert.Equal("100%", CodeGraphSearch.FindMethods(nodes, "100%").Single().Name);
        Assert.Equal("A_B", CodeGraphSearch.FindMethods(nodes, "A_B").Single().Name);
        Assert.Equal("List[0]", CodeGraphSearch.FindMethods(nodes, "List[0]").Single().Name);
    }

    private static CodeNode Node
    (
        string name,
        string className,
        string layer = "Other",
        string? route = null,
        string? file = null,
        string? methodId = null
    )
    {
        return new CodeNode
        (
            methodId ?? $"Acme.{className}.{name}()",
            name,
            className,
            "Acme",
            layer,
            file ?? "File.cs",
            1,
            2,
            null,
            "hash",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            true,
            "Method",
            route
        );
    }
}
