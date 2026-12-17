using CodeGraph.Extractor;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace CodeGraph.Tests;

public class LayerAndRouteTests
{
    [Theory]
    [InlineData("Shop.Web", "Controllers/HomeController.cs", "Shop.Web.Controllers", "HomeController", "Controller")]
    [InlineData("Shop.Core", "Services/BasketService.cs", "Shop.Core.Services", "BasketService", "Service")]
    [InlineData("Shop.Core", "Interfaces/IBasketService.cs", "Shop.Core.Interfaces", "IBasketService", "Service")]
    [InlineData("Shop.Core", "Payroll/PayrollManager.cs", "Shop.Core.Payroll", "PayrollManager", "Manager")]
    [InlineData("Shop.Core", "Orders/CreateOrderHandler.cs", "Shop.Core.Orders", "CreateOrderHandler", "Manager")]
    [InlineData("Shop.Business", "Payroll.cs", "Shop.Business", "Payroll", "Manager")]
    [InlineData("Shop.Infrastructure", "Data/EfRepository.cs", "Shop.Infrastructure.Data", "EfRepository", "Repository")]
    [InlineData("Shop.Infrastructure", "Data/CatalogContext.cs", "Shop.Infrastructure.Data", "CatalogContext", "Repository")]
    [InlineData("Shop.Core", "Entities/Basket.cs", "Shop.Core.Entities", "Basket", "Model")]
    [InlineData("Shop.Core", "Dtos/OrderDto.cs", "Shop.Core.Dtos", "OrderDto", "Model")]
    [InlineData("Shop.Core", "Models/Basket.cs", "Shop.Core.Models", "Basket", "Model")]
    [InlineData("Shop.UnitTests", "Services/BasketServiceTests.cs", "Shop.UnitTests.Services", "BasketServiceTests", "Test")]
    [InlineData("Shop.Tests", "HomeControllerTests.cs", "Shop.Tests", "HomeControllerTests", "Test")]
    [InlineData("Shop.Core", "Util/Clock.cs", "Shop.Core.Util", "Clock", "Other")]
    [InlineData("Shop.Latest", "Util/Clock.cs", "Shop.Latest.Util", "Clock", "Other")]
    public void Infer_uses_suffix_then_folder_names(string project, string path, string ns, string type, string expected)
    {
        Assert.Equal(expected, LayerRules.Infer(project, path, ns, type));
    }

    [Fact]
    public void Deepest_namespace_part_wins()
    {
        Assert.Equal("Service", LayerRules.Infer("Shop.Infrastructure", "Services/Mailer.cs", "Shop.Infrastructure.Services", "Mailer"));
    }

    [Fact]
    public void Api_controller_gets_the_Api_layer_and_razor_page_the_Page_layer()
    {
        Assert.Equal("Api", LayerRules.Infer("Shop.Web", "Api/ItemsController.cs", "Shop.Web.Api", "ItemsController", isController: true, isApiController: true));
        Assert.Equal("Api", LayerRules.Infer("Shop.PublicApi", "Endpoints/Create.cs", "Shop.PublicApi.Endpoints", "CreateEndpoint"));
        Assert.Equal("Page", LayerRules.Infer("Shop.Web", "Pages/Basket/Index.cshtml.cs", "Shop.Web.Pages.Basket", "IndexModel", isPageModel: true));
    }

    [Fact]
    public void No_product_specific_names_are_used()
    {
        string source = File.ReadAllText(FindFile("LayerRules.cs")) + File.ReadAllText(FindFile("RouteRules.cs"));
        Assert.DoesNotContain("Wrap", source, StringComparison.OrdinalIgnoreCase);
    }

    private const string Stubs = """
        using System;
        namespace Mvc
        {
            public class ControllerBase { }
            public class Controller : ControllerBase { }
            public class PageModel { }
            [AttributeUsage(AttributeTargets.All, AllowMultiple = true)] public class RouteAttribute : Attribute { public RouteAttribute(string t) { } }
            [AttributeUsage(AttributeTargets.All)] public class HttpGetAttribute : Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string t) { } }
            [AttributeUsage(AttributeTargets.All)] public class HttpPostAttribute : Attribute { public HttpPostAttribute() { } public HttpPostAttribute(string t) { } }
            [AttributeUsage(AttributeTargets.All)] public class NonActionAttribute : Attribute { }
            [AttributeUsage(AttributeTargets.All)] public class ApiControllerAttribute : Attribute { }
        }
        """;

    private static string? Route(string source, string typeName, string methodName, string? path = null)
    {
        CSharpCompilation compilation = CSharpCompilation.Create
        (
            "t",
            [CSharpSyntaxTree.ParseText(Stubs), CSharpSyntaxTree.ParseText("using Mvc;\n" + source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        INamedTypeSymbol type = compilation.GetTypeByMetadataName(typeName)!;
        IMethodSymbol method = type.GetMembers(methodName).OfType<IMethodSymbol>().First();
        return RouteRules.GetDeclaredRoutePath(method, path);
    }

    [Fact]
    public void Mvc_controller_uses_controller_and_action_names()
    {
        string source = "public class BasketController : Controller { public object Index() => null; private object Hidden() => null; [NonAction] public object Skip() => null; }";
        Assert.Equal("/Basket/Index", Route(source, "BasketController", "Index"));
        Assert.Null(Route(source, "BasketController", "Hidden"));
        Assert.Null(Route(source, "BasketController", "Skip"));
    }

    [Fact]
    public void Any_class_that_ends_with_Controller_gets_routes()
    {
        string source = "public class ReportController { public object Run() => null; }";
        Assert.Equal("/Report/Run", Route(source, "ReportController", "Run"));
    }

    [Fact]
    public void Attribute_templates_are_respected()
    {
        string source = """
            [ApiController, Route("api/items")]
            public class ItemsController : ControllerBase
            {
                [HttpGet("{id}")] public object Get(int id) => null;
                [HttpPost] public object Create() => null;
                [HttpGet("/health")] public object Health() => null;
                public object NotAnAction() => null;
            }
            [Route("[controller]/[action]")]
            public class ConvController : Controller { public object List() => null; }
            public class TopController : Controller { [Route("top/list")] public object List() => null; }
            """;
        Assert.Equal("/api/items/{id}", Route(source, "ItemsController", "Get"));
        Assert.Equal("/api/items", Route(source, "ItemsController", "Create"));
        Assert.Equal("/health", Route(source, "ItemsController", "Health"));
        Assert.Null(Route(source, "ItemsController", "NotAnAction"));
        Assert.Equal("/Conv/List", Route(source, "ConvController", "List"));
        Assert.Equal("/top/list", Route(source, "TopController", "List"));
    }

    [Fact]
    public void Razor_page_route_comes_from_the_Pages_folder()
    {
        string source = "public class IndexModel : PageModel { public void OnGet() { } public void OnPostAsync() { } public void Helper() { } }";
        Assert.Equal("/Basket", Route(source, "IndexModel", "OnGet", "Pages/Basket/Index.cshtml.cs"));
        Assert.Equal("/Basket", Route(source, "IndexModel", "OnPostAsync", "Pages\\Basket\\Index.cshtml.cs"));
        Assert.Null(Route(source, "IndexModel", "Helper", "Pages/Basket/Index.cshtml.cs"));
        Assert.Equal("/", RouteRules.GetPageUrl("Pages/Index.cshtml"));
        Assert.Equal("/Account/Login", RouteRules.GetPageUrl("Pages/Account/Login.cshtml"));
        Assert.Equal("/Admin/Users/Edit", RouteRules.GetPageUrl("Areas/Admin/Pages/Users/Edit.cshtml"));
        Assert.Null(RouteRules.GetPageUrl("Views/Home/Index.cshtml"));
    }

    private static string FindFile(string name)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            string candidate = Path.Combine(directory, "CodeGraph.Extractor", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = Path.GetDirectoryName(directory);
        }

        throw new FileNotFoundException(name);
    }
}
