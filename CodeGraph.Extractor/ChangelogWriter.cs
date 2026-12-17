using System.Text;
using CodeGraph.Shared;

namespace CodeGraph.Extractor;

internal static class ChangelogWriter
{
    public static async Task WriteAsync
    (
        string directory,
        IReadOnlyCollection<CodeNode> newNodes,
        IReadOnlyCollection<CodeNode> changedNodes,
        IReadOnlyCollection<CodeNode> removedNodes
    )
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("CodeGraph:ChangelogDirectory is required.");
        }

        Directory.CreateDirectory(directory);
        DateTime today = DateTime.Today;
        StringBuilder content = new();
        content.AppendLine($"## Changes for {today:yyyy-MM-dd}");
        AppendSection(content, "New", newNodes);
        AppendSection(content, "Changed", changedNodes);
        AppendSection(content, "Removed", removedNodes);

        string path = Path.Combine(directory, $"{today:yyyy-MM-dd}.md");
        await File.WriteAllTextAsync(path, content.ToString(), Encoding.UTF8);
    }

    private static void AppendSection
    (
        StringBuilder content,
        string heading,
        IReadOnlyCollection<CodeNode> nodes
    )
    {
        content.AppendLine();
        content.AppendLine($"### {heading} ({nodes.Count})");
        foreach (CodeNode node in nodes.OrderBy(node => node.MethodId, StringComparer.Ordinal))
        {
            content.AppendLine($"- {node.MethodId}");
        }
    }
}
