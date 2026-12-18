using CodeGraph.Extractor;
using CodeGraph.Shared;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CodeGraph.Tests;

public class ClosedGenericTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Data;
        using System.Threading.Tasks;

        namespace Shop
        {
            public static class Dapper
            {
                public static Task<IEnumerable<T>> QueryAsync<T>(this IDbConnection c, string sql, object? p = null, CommandType? commandType = null) => null!;
                public static Task<int> ExecuteAsync(this IDbConnection c, string sql, object? p = null, CommandType? commandType = null) => null!;
            }

            public interface ITableObject { }
            public class Organization : ITableObject { }
            public class Cipher : ITableObject { }
            public class Device : ITableObject { }
            public class Group : ITableObject { }
            public class User : ITableObject { }

            public interface IRepository<T, TId> where T : class
            {
                Task<T?> GetByIdAsync(TId id);
                Task UpsertAsync(T item);
                Task DeleteAsync(T item);
            }

            public abstract class Repository<T, TId> : IRepository<T, TId> where T : class, ITableObject
            {
                protected IDbConnection Connection = null!;
                protected string Schema { get; private set; } = "dbo";
                protected string Table { get; private set; } = typeof(T).Name;

                public virtual async Task<T?> GetByIdAsync(TId id)
                {
                    await Connection.QueryAsync<T>($"[{Schema}].[{Table}_ReadById]", new { id }, commandType: CommandType.StoredProcedure);
                    return null;
                }

                public virtual Task CreateAsync(T item) =>
                    Connection.ExecuteAsync($"[{Schema}].[{Table}_Create]", item, commandType: CommandType.StoredProcedure);

                public virtual Task ReplaceAsync(T item) =>
                    Connection.ExecuteAsync($"[{Schema}].[{Table}_Update]", item, commandType: CommandType.StoredProcedure);

                public virtual Task DeleteAsync(T item) =>
                    Connection.ExecuteAsync($"[{Schema}].[{Table}_DeleteById]", item, commandType: CommandType.StoredProcedure);

                public virtual async Task UpsertAsync(T item)
                {
                    await CreateAsync(item);
                    await ReplaceAsync(item);
                }
            }

            public interface IOrganizationRepository : IRepository<Organization, Guid> { }
            public interface ICipherRepository : IRepository<Cipher, Guid> { }

            public class OrganizationRepository : Repository<Organization, Guid>, IOrganizationRepository
            {
                public Task Inner(Guid id) => GetByIdAsync(id);
            }

            public class CipherRepository : Repository<Cipher, Guid>, ICipherRepository { }

            public interface IGroupRepository : IRepository<Group, Guid> { }
            public interface IUserRepository : IRepository<User, Guid> { }
            public class GroupRepository : Repository<Group, Guid>, IGroupRepository { }
            public class UserRepository : Repository<User, Guid>, IUserRepository
            {
                public override Task DeleteAsync(User item) =>
                    Connection.ExecuteAsync("[dbo].[User_DeleteById]", item, commandType: CommandType.StoredProcedure);
            }

            public interface IDeviceRepository : IRepository<Device, Guid> { }
            public class DeviceRepository : Repository<Device, Guid>, IDeviceRepository
            {
                public override Task<Device?> GetByIdAsync(Guid id) => Task.FromResult<Device?>(null);
            }

            public class Policy { }
            public class Folder { }
            public abstract class SharedRepository<T, TId> : IRepository<T, TId> where T : class
            {
                public virtual Task<T?> GetByIdAsync(TId id) => Task.FromResult<T?>(null);
                public virtual Task UpsertAsync(T item) => Task.CompletedTask;
                public virtual Task DeleteAsync(T item) => Task.CompletedTask;
            }
            public interface IPolicyRepository : IRepository<Policy, Guid> { }
            public interface IFolderRepository : IRepository<Folder, Guid> { }
            public class PolicyRepository : SharedRepository<Policy, Guid>, IPolicyRepository { }
            public class FolderRepository : SharedRepository<Folder, Guid>, IFolderRepository { }
            public class SharedCallers
            {
                private readonly IPolicyRepository _policies = null!;
                private readonly IFolderRepository _folders = null!;
                public Task Policy(Guid id) => _policies.GetByIdAsync(id);
                public Task Folder(Guid id) => _folders.GetByIdAsync(id);
            }

            public class UserOnlyController
            {
                private readonly IUserRepository _users = null!;
                private readonly IDeviceRepository _devices = null!;
                public Task Delete(Guid id) => _users.GetByIdAsync(id);
                public Task Device(Guid id) => _devices.GetByIdAsync(id);
            }

            public class OrganizationsController
            {
                private readonly IOrganizationRepository _orgs = null!;
                private readonly OrganizationRepository _concrete = null!;
                public Task Get(Guid id) => _orgs.GetByIdAsync(id);
                public Task Save(Organization item) => _orgs.UpsertAsync(item);
                public Task Direct(Guid id) => _concrete.GetByIdAsync(id);
                private readonly IGroupRepository _groups = null!;
                public Task RemoveGroup(Group group) => _groups.DeleteAsync(group);
            }

            public class GenericCaller<T> where T : class
            {
                private readonly IRepository<T, Guid> _repository = null!;
                public Task Any(Guid id) => _repository.GetByIdAsync(id);
            }
        }
        """;

    private static (ExtractionResult Result, Dictionary<string, CodeNode> Nodes) Run()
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
        SqlCatalog catalog = SqlCatalog.Parse
        (
            new[] { "Organization", "Cipher", "Device", "Group", "User" }
                .SelectMany(name => new[] { "ReadById", "Create", "Update", "DeleteById" }.Select(suffix => $"{name}_{suffix}"))
                .Select((name, index) => ($"{index}.sql", $"CREATE PROCEDURE [dbo].[{name}] AS SELECT 1"))
        );
        RoslynGraphExtractor extractor = new
        (
            Options.Create(new CodeGraphOptions { SolutionPath = "/src/Shop.sln" }),
            NullLogger<RoslynGraphExtractor>.Instance
        );
        ExtractionResult result = extractor.ExtractLoadedAsync(project.Solution, catalog, CancellationToken.None).GetAwaiter().GetResult();
        return (result, result.Nodes.ToDictionary(node => node.MethodId, StringComparer.Ordinal));
    }

    /// <summary>Procedures reached from a member the way get_db_footprint walks: calls, and implementations of called interface members.</summary>
    private static List<string> Footprint(ExtractionResult result, string startId)
    {
        HashSet<string> seen = [startId];
        Queue<string> queue = new([startId]);
        List<string> procedures = [];
        while (queue.Count > 0)
        {
            string id = queue.Dequeue();
            foreach (CodeEdge edge in result.Edges.Where(item => item.CallerId == id))
            {
                if (edge.EdgeType == "executes")
                {
                    procedures.Add(edge.CalleeId);
                }
                else if (edge.EdgeType is "calls" or "implements" && seen.Add(edge.CalleeId))
                {
                    queue.Enqueue(edge.CalleeId);
                }

                if (edge.EdgeType == "calls")
                {
                    foreach (CodeEdge impl in result.Edges.Where(item => item.EdgeType == "implements" && item.CalleeId == edge.CalleeId))
                    {
                        if (seen.Add(impl.CallerId))
                        {
                            queue.Enqueue(impl.CallerId);
                        }
                    }
                }
            }
        }

        return procedures.Distinct().Order().ToList();
    }

    /// <summary>Callers of a node the way the Forge tools list them: edges into the node, and calls into interface members the node implements.</summary>
    private static HashSet<string> Callers(ExtractionResult result, string id)
    {
        HashSet<string> callers = result.Edges.Where(edge => edge.CalleeId == id).Select(edge => edge.CallerId).ToHashSet(StringComparer.Ordinal);
        foreach (CodeEdge implemented in result.Edges.Where(edge => edge.EdgeType == "implements" && edge.CallerId == id))
        {
            callers.UnionWith(result.Edges.Where(edge => edge.EdgeType == "calls" && edge.CalleeId == implemented.CalleeId).Select(edge => edge.CallerId));
        }

        return callers;
    }

    private static HashSet<string> CallersToDepth(ExtractionResult result, string id, int depth)
    {
        HashSet<string> seen = [id];
        HashSet<string> frontier = [id];
        for (int level = 0; level < depth; level++)
        {
            HashSet<string> next = [];
            foreach (string current in frontier)
            {
                foreach (string caller in Callers(result, current))
                {
                    if (seen.Add(caller))
                    {
                        next.Add(caller);
                    }
                }
            }

            frontier = next;
        }

        seen.Remove(id);
        return seen;
    }

    private static string Id(ExtractionResult result, string contains) =>
        result.Nodes.Single(node => node.MethodId.Contains(contains, StringComparison.Ordinal)).MethodId;

    [Fact]
    public void Interface_receiver_gives_only_the_procedures_of_its_own_type_argument()
    {
        (ExtractionResult result, _) = Run();

        Assert.Equal(["db:proc:dbo.Organization_ReadById"], Footprint(result, Id(result, "OrganizationsController.Get(")));
    }

    [Fact]
    public void Class_receiver_and_inherited_call_in_a_subclass_give_only_their_own_procedures()
    {
        (ExtractionResult result, _) = Run();

        Assert.Equal(["db:proc:dbo.Organization_ReadById"], Footprint(result, Id(result, "OrganizationsController.Direct(")));
        Assert.Equal(["db:proc:dbo.Organization_ReadById"], Footprint(result, Id(result, "OrganizationRepository.Inner(")));
    }

    [Fact]
    public void Method_that_calls_other_generic_members_gets_their_procedures_of_the_same_type_argument()
    {
        (ExtractionResult result, _) = Run();

        Assert.Equal
        (
            ["db:proc:dbo.Organization_Create", "db:proc:dbo.Organization_Update"],
            Footprint(result, Id(result, "OrganizationsController.Save("))
        );
    }

    [Fact]
    public void Open_generic_members_have_no_procedure_edges_and_unused_types_make_no_closed_node()
    {
        (ExtractionResult result, Dictionary<string, CodeNode> nodes) = Run();

        string open = Id(result, "Shop.Repository<T, TId>.GetByIdAsync(");
        Assert.Empty(result.Edges.Where(edge => edge.CallerId == open && edge.EdgeType == "executes"));
        Assert.DoesNotContain(nodes.Keys, id => id.Contains("Cipher", StringComparison.Ordinal) && id.Contains("GetByIdAsync", StringComparison.Ordinal) && nodes[id].Role == "closed-generic");
        Assert.Empty(result.Edges.Where(edge => edge.EdgeType == "executes" && edge.CalleeId.Contains("Cipher", StringComparison.Ordinal)));
        Assert.Empty(result.Edges.Where(edge => edge.EdgeType == "executes" && edge.CalleeId.Contains("Device", StringComparison.Ordinal)));
    }

    [Fact]
    public void Closed_node_has_role_layer_and_a_calls_edge_to_the_open_member()
    {
        (ExtractionResult result, Dictionary<string, CodeNode> nodes) = Run();

        CodeNode closed = nodes.Values.Single(node => node.Role == "closed-generic" && node.MethodId.Contains("Shop.Repository<Shop.Organization, System.Guid>.GetByIdAsync", StringComparison.Ordinal));
        CodeNode open = nodes[Id(result, "Shop.Repository<T, TId>.GetByIdAsync(")];

        Assert.Equal(open.Layer, closed.Layer);
        Assert.Equal(open.FilePath, closed.FilePath);
        Assert.Equal(open.LineStart, closed.LineStart);
        Assert.Equal(open.MemberKind, closed.MemberKind);
        Assert.Contains(new CodeEdge(closed.MethodId, open.MethodId, "calls"), result.Edges);
    }

    [Fact]
    public void Caller_with_an_open_type_argument_gets_no_database_edge()
    {
        (ExtractionResult result, _) = Run();

        Assert.Empty(Footprint(result, Id(result, "GenericCaller<T>.Any(")));
    }

    [Fact]
    public void Controller_no_longer_calls_the_open_interface_member_directly()
    {
        (ExtractionResult result, _) = Run();

        string controller = Id(result, "OrganizationsController.Get(");
        string[] callees = result.Edges.Where(edge => edge.CallerId == controller && edge.EdgeType == "calls").Select(edge => edge.CalleeId).ToArray();

        Assert.Single(callees);
        Assert.Contains("Organization, System.Guid", callees[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Another_class_that_overrides_the_open_interface_member_does_not_leak_into_the_footprint()
    {
        (ExtractionResult result, _) = Run();

        Assert.Equal(["db:proc:dbo.Group_DeleteById"], Footprint(result, Id(result, "OrganizationsController.RemoveGroup(")));
    }

    [Fact]
    public void Caller_that_uses_only_the_user_repository_never_appears_under_the_organization_nodes_at_depth_1_to_3()
    {
        (ExtractionResult result, Dictionary<string, CodeNode> nodes) = Run();
        string userOnly = Id(result, "UserOnlyController.Delete(");

        foreach (CodeNode node in nodes.Values.Where(item => item.Role == "closed-generic" && item.MethodId.Contains("Organization, System.Guid", StringComparison.Ordinal)))
        {
            for (int depth = 1; depth <= 3; depth++)
            {
                Assert.DoesNotContain(userOnly, CallersToDepth(result, node.MethodId, depth));
            }
        }
    }

    [Fact]
    public void Every_direct_caller_of_a_closed_node_has_an_edge_to_that_node_or_to_a_closed_interface_it_implements()
    {
        (ExtractionResult result, Dictionary<string, CodeNode> nodes) = Run();
        foreach (CodeNode node in nodes.Values.Where(item => item.Role == "closed-generic"))
        {
            HashSet<string> allowed = [node.MethodId];
            allowed.UnionWith(result.Edges.Where(edge => edge.EdgeType == "implements" && edge.CallerId == node.MethodId).Select(edge => edge.CalleeId));
            foreach (string caller in Callers(result, node.MethodId))
            {
                bool direct = result.Edges.Any(edge => edge.CallerId == caller && allowed.Contains(edge.CalleeId));
                Assert.True(direct, $"{caller} is listed as a caller of {node.MethodId} without a call to it");
            }
        }
    }

    [Fact]
    public void Interface_call_is_closed_when_the_implementation_is_an_override_in_a_subclass()
    {
        (ExtractionResult result, Dictionary<string, CodeNode> nodes) = Run();
        string caller = Id(result, "UserOnlyController.Device(");
        string[] callees = result.Edges.Where(edge => edge.CallerId == caller && edge.EdgeType == "calls").Select(edge => edge.CalleeId).ToArray();

        Assert.Single(callees);
        Assert.Equal("closed-generic", nodes[callees[0]].Role);
        Assert.DoesNotContain("<T", callees[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Closed_class_node_is_found_under_the_one_concrete_subclass()
    {
        (_, Dictionary<string, CodeNode> nodes) = Run();
        CodeNode closed = nodes.Values.Single(node => node.Role == "closed-generic" && node.MethodId.Contains("Shop.Repository<Shop.Organization, System.Guid>.GetByIdAsync", StringComparison.Ordinal));

        Assert.Equal("Shop.OrganizationRepository", closed.ClassName);
        Assert.Equal("GetByIdAsync", closed.Name);
        Assert.Contains("Shop.Repository<Shop.Organization, System.Guid>", closed.MethodId, StringComparison.Ordinal);
    }

    [Fact]
    public void Closed_interface_node_is_found_under_the_one_closed_sub_interface()
    {
        (_, Dictionary<string, CodeNode> nodes) = Run();
        CodeNode closed = nodes.Values.Single(node => node.Role == "closed-generic" && node.MethodId.Contains("Shop.IRepository<Shop.Organization, System.Guid>.GetByIdAsync", StringComparison.Ordinal));

        Assert.Equal("Shop.IOrganizationRepository", closed.ClassName);
        Assert.Equal("GetByIdAsync", closed.Name);
    }

    [Fact]
    public void Shared_generic_implementation_does_not_connect_the_callers_of_two_type_arguments()
    {
        (ExtractionResult result, Dictionary<string, CodeNode> nodes) = Run();
        string folderCaller = Id(result, "SharedCallers.Folder(");
        CodeNode policy = nodes.Values.Single(node => node.Role == "closed-generic" && node.MethodId.Contains("Shop.IRepository<Shop.Policy, System.Guid>.GetByIdAsync", StringComparison.Ordinal));

        for (int depth = 1; depth <= 3; depth++)
        {
            Assert.DoesNotContain(folderCaller, CallersToDepth(result, policy.MethodId, depth));
        }

        Assert.Contains(Id(result, "SharedCallers.Policy("), CallersToDepth(result, policy.MethodId, 1));
    }
}
