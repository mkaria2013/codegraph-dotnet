using System.Text.RegularExpressions;

namespace CodeGraph.Extractor;

/// <summary>
/// Generic layer rules. They use class suffixes and folder or namespace names only.
/// Layer names match LAYER_ORDER in the Forge contract.
/// </summary>
public static class LayerRules
{
    private static readonly Regex Splitter = new(@"[./\\:_\- ]+", RegexOptions.Compiled);

    private static readonly (string Suffix, string Layer)[] ClassSuffixes =
    [
        ("Controller", "Controller"),
        ("Endpoint", "Api"),
        ("Endpoints", "Api"),
        ("Service", "Service"),
        ("Services", "Service"),
        ("Manager", "Manager"),
        ("Handler", "Manager"),
        ("Repository", "Repository"),
        ("Repo", "Repository"),
        ("DbContext", "Repository"),
        ("Dto", "Model"),
        ("Entity", "Model"),
        ("ViewModel", "Model"),
        ("Model", "Model")
    ];

    private static readonly Dictionary<string, string> FolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Controllers"] = "Controller",
        ["Controller"] = "Controller",
        ["Api"] = "Api",
        ["Apis"] = "Api",
        ["Endpoints"] = "Api",
        ["Services"] = "Service",
        ["Service"] = "Service",
        ["Managers"] = "Manager",
        ["Manager"] = "Manager",
        ["Business"] = "Manager",
        ["Handlers"] = "Manager",
        ["Handler"] = "Manager",
        ["Repositories"] = "Repository",
        ["Repository"] = "Repository",
        ["Data"] = "Repository",
        ["Infrastructure"] = "Repository",
        ["Models"] = "Model",
        ["Model"] = "Model",
        ["Entities"] = "Model",
        ["Entity"] = "Model",
        ["DTOs"] = "Model",
        ["Dtos"] = "Model",
        ["Dto"] = "Model",
        ["Pages"] = "Page"
    };

    /// <summary>
    /// Returns one layer name for a code member.
    /// </summary>
    /// <param name="projectName">The project that holds the file.</param>
    /// <param name="relativePath">The file path, relative to the project folder. Use null when unknown.</param>
    /// <param name="namespaceName">The namespace of the type.</param>
    /// <param name="typeName">The simple name of the containing type.</param>
    /// <param name="isController">True when the type derives from Controller or ControllerBase.</param>
    /// <param name="isApiController">True when the type has the ApiController attribute.</param>
    /// <param name="isPageModel">True when the type derives from PageModel.</param>
    public static string Infer
    (
        string? projectName,
        string? relativePath,
        string? namespaceName,
        string? typeName,
        bool isController = false,
        bool isApiController = false,
        bool isPageModel = false
    )
    {
        List<string> namespaceTokens = Tokens(namespaceName);
        List<string> folderTokens = Tokens(Path.GetDirectoryName(relativePath ?? string.Empty));
        List<string> projectTokens = Tokens(projectName);

        if (IsTestName(typeName)
            || namespaceTokens.Concat(folderTokens).Concat(projectTokens).Any(IsTestName))
        {
            return "Test";
        }

        if (isPageModel || IsPageFile(relativePath))
        {
            return "Page";
        }

        if (isController || (typeName?.EndsWith("Controller", StringComparison.Ordinal) ?? false))
        {
            return isApiController || HasToken(namespaceTokens, "Api") || HasToken(projectTokens, "Api")
                ? "Api"
                : "Controller";
        }

        string? bySuffix = FromSuffix(typeName);
        if (bySuffix is not null)
        {
            return bySuffix;
        }

        foreach (List<string> tokens in new[] { namespaceTokens, folderTokens, projectTokens })
        {
            for (int index = tokens.Count - 1; index >= 0; index--)
            {
                if (FolderNames.TryGetValue(tokens[index], out string? layer) && layer != "Page")
                {
                    return layer;
                }
            }
        }

        return "Other";
    }

    /// <summary>
    /// True when a name means a test project, folder or class.
    /// </summary>
    public static bool IsTestName(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        return token.Equals("Test", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Tests", StringComparison.OrdinalIgnoreCase)
            || token.EndsWith("Tests", StringComparison.Ordinal)
            || token.EndsWith("Test", StringComparison.Ordinal) && token.Length > 4;
    }

    private static bool IsPageFile(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        string normalized = relativePath.Replace('\\', '/');
        return normalized.EndsWith(".cshtml.cs", StringComparison.OrdinalIgnoreCase)
            && (normalized.StartsWith("Pages/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/Pages/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("Areas/", StringComparison.OrdinalIgnoreCase));
    }

    private static string? FromSuffix(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName))
        {
            return null;
        }

        foreach ((string suffix, string layer) in ClassSuffixes)
        {
            if (typeName.Length > suffix.Length && typeName.EndsWith(suffix, StringComparison.Ordinal))
            {
                return layer;
            }
        }

        return null;
    }

    private static bool HasToken(List<string> tokens, string name) =>
        tokens.Any(token => token.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static List<string> Tokens(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        return Splitter.Split(value).Where(part => part.Length > 0).ToList();
    }
}
