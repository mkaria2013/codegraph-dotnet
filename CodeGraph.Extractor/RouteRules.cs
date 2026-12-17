using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace CodeGraph.Extractor;

/// <summary>
/// Generic route rules for MVC controllers, attribute routes and Razor Pages.
/// </summary>
public static class RouteRules
{
    private static readonly Regex PageHandler = new
    (
        @"^On(Get|Post|Put|Delete|Patch|Head|Options)(Async)?(?<name>[A-Za-z0-9_]*)$",
        RegexOptions.Compiled
    );

    private static readonly HashSet<string> HttpAttributes = new(StringComparer.Ordinal)
    {
        "HttpGetAttribute", "HttpPostAttribute", "HttpPutAttribute", "HttpDeleteAttribute",
        "HttpPatchAttribute", "HttpHeadAttribute", "HttpOptionsAttribute"
    };

    /// <summary>
    /// Returns the URL path of an action or a page handler. Returns null for other methods.
    /// </summary>
    /// <param name="symbol">The method symbol.</param>
    /// <param name="relativePath">The file path, relative to the project folder.</param>
    public static string? GetDeclaredRoutePath(IMethodSymbol symbol, string? relativePath = null)
    {
        if (symbol.MethodKind is not MethodKind.Ordinary
            || symbol.IsStatic
            || symbol.DeclaredAccessibility != Accessibility.Public
            || symbol.ContainingType is null)
        {
            return null;
        }

        INamedTypeSymbol type = symbol.ContainingType;
        if (IsPageModel(type))
        {
            return GetPageRoute(symbol, relativePath);
        }

        if (!IsController(type)
            || HasAttribute(symbol, "NonActionAttribute")
            || symbol.IsAbstract && type.TypeKind == TypeKind.Interface)
        {
            return null;
        }

        string controller = type.Name.EndsWith("Controller", StringComparison.Ordinal) && type.Name.Length > "Controller".Length
            ? type.Name[..^"Controller".Length]
            : type.Name;
        string? classTemplate = GetRouteTemplate(type);
        (bool hasHttp, string? httpTemplate) = GetHttpInfo(symbol);
        string? actionTemplate = httpTemplate ?? GetFirstStringArgument(FindAttribute(symbol, "RouteAttribute"));

        string? path;
        if (actionTemplate is not null && IsAbsolute(actionTemplate))
        {
            path = actionTemplate;
        }
        else if (classTemplate is not null)
        {
            if (actionTemplate is null && !hasHttp && !classTemplate.Contains("[action]", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            path = actionTemplate is null ? classTemplate : $"{classTemplate.Trim('/')}/{actionTemplate.Trim('/')}";
        }
        else if (actionTemplate is not null)
        {
            path = actionTemplate;
        }
        else
        {
            path = $"{controller}/{symbol.Name}";
        }

        path = path
            .Replace("[controller]", controller, StringComparison.OrdinalIgnoreCase)
            .Replace("[action]", symbol.Name, StringComparison.OrdinalIgnoreCase);
        return Normalize(path);
    }

    /// <summary>
    /// Returns the URL path of a Razor Page, from its file path under the Pages folder.
    /// </summary>
    public static string? GetPageUrl(string? pathUnderProject)
    {
        if (string.IsNullOrWhiteSpace(pathUnderProject))
        {
            return null;
        }

        string normalized = pathUnderProject.Replace('\\', '/');
        int index = normalized.LastIndexOf("Pages/", StringComparison.OrdinalIgnoreCase);
        if (index < 0 || (index > 0 && normalized[index - 1] != '/'))
        {
            return null;
        }

        string rest = normalized[(index + "Pages/".Length)..];
        Match area = Regex.Match(normalized[..index], @"(?:^|/)Areas/(?<area>[^/]+)/$", RegexOptions.IgnoreCase);
        if (area.Success)
        {
            rest = area.Groups["area"].Value + "/" + rest;
        }

        foreach (string extension in new[] { ".cshtml.cs", ".cshtml" })
        {
            if (rest.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                rest = rest[..^extension.Length];
                break;
            }
        }

        if (rest.EndsWith("/Index", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[..^"/Index".Length];
        }
        else if (rest.Equals("Index", StringComparison.OrdinalIgnoreCase))
        {
            rest = string.Empty;
        }

        return Normalize(rest);
    }

    public static string? GetRouteTemplate(INamedTypeSymbol? type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            string? template = GetFirstStringArgument(FindAttribute(current, "RouteAttribute"));
            if (template is not null)
            {
                return template;
            }
        }

        return null;
    }

    public static string? GetHttpTemplate(IMethodSymbol method) => GetHttpInfo(method).Template;

    internal static bool IsController(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract)
        {
            return false;
        }

        if (type.Name.EndsWith("Controller", StringComparison.Ordinal))
        {
            return true;
        }

        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name is "Controller" or "ControllerBase")
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsApiController(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (HasAttribute(current, "ApiControllerAttribute"))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsPageModel(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name is "PageModel")
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetPageRoute(IMethodSymbol symbol, string? relativePath)
    {
        Match match = PageHandler.Match(symbol.Name);
        if (!match.Success)
        {
            return null;
        }

        string? url = GetPageUrl(relativePath);
        return url;
    }

    private static (bool HasHttp, string? Template) GetHttpInfo(IMethodSymbol method)
    {
        AttributeData? http = method.GetAttributes().FirstOrDefault
        (
            attribute => attribute.AttributeClass is not null && HttpAttributes.Contains(attribute.AttributeClass.Name)
        );
        return (http is not null, GetFirstStringArgument(http));
    }

    private static bool HasAttribute(ISymbol symbol, string name) => FindAttribute(symbol, name) is not null;

    private static AttributeData? FindAttribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(attribute => attribute.AttributeClass?.Name == name);

    private static string? GetFirstStringArgument(AttributeData? attribute)
    {
        if (attribute is null || attribute.ConstructorArguments.Length == 0)
        {
            return null;
        }

        return attribute.ConstructorArguments[0].Value as string;
    }

    private static bool IsAbsolute(string template) =>
        template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal);

    private static string Normalize(string path)
    {
        string value = path.Trim().Replace('\\', '/');
        if (value.StartsWith("~/", StringComparison.Ordinal))
        {
            value = value[1..];
        }

        if (!value.StartsWith('/'))
        {
            value = "/" + value;
        }

        while (value.Contains("//", StringComparison.Ordinal))
        {
            value = value.Replace("//", "/", StringComparison.Ordinal);
        }

        return value.Length > 1 ? value.TrimEnd('/') : value;
    }
}
