namespace CodeGraph.Shared;

/// <summary>
/// In-memory name and path matching for encrypted nodes.
/// Contains checks are literal and case-insensitive, including % _ and [.
/// </summary>
public static class CodeGraphSearch
{
    /// <summary>
    /// Matches method id, name, class, and route, then applies find_method ordering.
    /// </summary>
    public static IReadOnlyList<CodeNode> FindMethods
    (
        IEnumerable<CodeNode> activeNodes,
        string value,
        int limit = 50
    )
    {
        int safeLimit = Math.Clamp(limit, 1, 50);
        return activeNodes
            .Where(node => Matches(node, value, includeFilePath: false))
            .OrderBy(node => ExactName(node, value))
            .ThenBy(node => node.ClassName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .Take(safeLimit)
            .ToList();
    }

    /// <summary>
    /// Matches method id, name, class, route, and file path, then applies feature-stack ordering.
    /// </summary>
    public static IReadOnlyList<CodeNode> FindFeatureStack
    (
        IEnumerable<CodeNode> activeNodes,
        string value,
        int limit = 80
    )
    {
        int safeLimit = Math.Clamp(limit, 1, 80);
        return activeNodes
            .Where(node => Matches(node, value, includeFilePath: true))
            .OrderBy(node => LayerRank(node.Layer))
            .ThenBy(node => node.ClassName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .Take(safeLimit)
            .ToList();
    }

    private static bool Matches(CodeNode node, string value, bool includeFilePath)
    {
        if (Contains(node.MethodId, value)
            || Contains(node.Name, value)
            || Contains(node.ClassName, value)
            || Contains(node.RoutePath, value))
        {
            return true;
        }

        return includeFilePath && Contains(node.FilePath, value);
    }

    private static bool Contains(string? field, string value)
    {
        if (string.IsNullOrEmpty(field))
        {
            return false;
        }

        return field.Contains(value, StringComparison.OrdinalIgnoreCase);
    }

    private static int ExactName(CodeNode node, string value)
    {
        if (string.Equals(node.Name, value, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return 1;
    }

    private static int LayerRank(string layer)
    {
        if (layer.Equals("Script", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (layer.Equals("Route", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (layer.Equals("View", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (layer.Equals("Controller", StringComparison.OrdinalIgnoreCase))
        {
            return 4;
        }

        if (layer.Equals("Service", StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }

        if (layer.Equals("Manager", StringComparison.OrdinalIgnoreCase))
        {
            return 6;
        }

        if (layer.Equals("Repository", StringComparison.OrdinalIgnoreCase))
        {
            return 7;
        }

        if (layer.Equals("Model", StringComparison.OrdinalIgnoreCase))
        {
            return 8;
        }

        return 9;
    }
}
