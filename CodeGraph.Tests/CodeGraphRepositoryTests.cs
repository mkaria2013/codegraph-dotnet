using System.Security.Cryptography;
using CodeGraph.Shared;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace CodeGraph.Tests;

public class CodeGraphRepositoryTests
{
    private const string SourceId = "cg-test";

    [SkippableFact]
    public async Task Legacy_rows_block_incremental_save_and_full_save_encrypts()
    {
        await using CgSession session = await CgSession.OpenAsync();
        await session.ResetAsync();
        try
        {
            await session.InsertLegacyAsync();

            await Assert.ThrowsAsync<CodeGraphLegacyPlaintextException>(() => session.Repository.GetAllNodesAsync());
            await Assert.ThrowsAsync<CodeGraphLegacyPlaintextException>
            (
                () => session.Repository.SaveExtractionAsync([], [], [], [], fullBuild: false)
            );

            CodeNode payroll = session.PayrollNode();
            await session.Repository.SaveExtractionAsync([payroll], [], [], [], fullBuild: true);

            StoredNode stored = await session.ReadSingleNodeAsync();
            Assert.Equal(string.Empty, stored.Name);
            Assert.Equal(string.Empty, stored.ClassName);
            Assert.True(string.IsNullOrEmpty(stored.Summary));
            Assert.Equal(string.Empty, stored.FilePath);
            Assert.True(string.IsNullOrEmpty(stored.RoutePath));
            Assert.NotNull(stored.Payload);
            Assert.True(stored.Payload!.Length > 0);
            Assert.Equal(session.Protector.MethodIdKey(payroll.MethodId), stored.MethodId);
            Assert.DoesNotContain("VisibleName", stored.Name);
            Assert.Equal(0, await session.CountLegacyAsync());

            CodeNode? loaded = await session.Repository.GetMethodAsync(payroll.MethodId);
            Assert.Equal("Payroll", loaded?.Name);
            Assert.Equal("secret summary", loaded?.Summary);
            IReadOnlyDictionary<string, CodeNode> all = await session.Repository.GetAllNodesAsync();
            Assert.True(all.ContainsKey(payroll.MethodId));
        }
        finally
        {
            await session.ResetAsync();
        }
    }

    [SkippableFact]
    public async Task Search_layer_and_call_graph_round_trip()
    {
        await using CgSession session = await CgSession.OpenAsync();
        await session.ResetAsync();
        try
        {
            CodeNode caller = session.Node("Caller.Run()", "Caller", "Caller", "Controller");
            CodeNode face = session.Node("IFace.Do()", "Do", "IFace", "Manager");
            CodeNode impl = session.Node("Impl.Do()", "DoImpl", "Impl", "Manager");
            CodeNode payroll = session.PayrollNode();
            CodeEdge[] edges =
            [
                new CodeEdge(caller.MethodId, face.MethodId, "calls", "acme", SourceId),
                new CodeEdge(impl.MethodId, face.MethodId, "implements", "acme", SourceId)
            ];
            await session.Repository.SaveExtractionAsync
            (
                [caller, face, impl, payroll],
                edges,
                [],
                [],
                fullBuild: true
            );

            Assert.Equal("Payroll", (await session.Repository.FindMethodsAsync("roll")).Single().Name);
            string[] managers = (await session.Repository.GetLayerAsync("Manager")).Select(node => node.Name).ToArray();
            Assert.Equal(["Do", "DoImpl"], managers);

            IReadOnlyList<GraphNodeResult> callers = await session.Repository.TraverseAsync(impl.MethodId, 1, callers: true);
            Assert.Contains(callers, node => node.Name == "Caller" && node.EdgeType == "calls");

            IReadOnlyList<GraphNodeResult> callees = await session.Repository.TraverseAsync(caller.MethodId, 1, callers: false);
            Assert.Contains(callees, node => node.Name == "Do" && node.EdgeType == "calls");
            Assert.Contains(callees, node => node.Name == "DoImpl" && node.EdgeType == "implements");

            await session.Repository.SaveExtractionAsync
            (
                [caller, face, payroll],
                [],
                [],
                [impl.MethodId],
                fullBuild: false
            );
            Assert.Empty(await session.Repository.FindMethodsAsync("DoImpl"));
            Assert.Null(await session.Repository.GetMethodAsync(impl.MethodId));
            Assert.DoesNotContain(await session.Repository.GetLayerAsync("Manager"), node => node.Name == "DoImpl");
        }
        finally
        {
            await session.ResetAsync();
        }
    }

    [SkippableFact]
    public async Task Product_read_spans_sources_and_shared_ids_need_source_id()
    {
        string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using CgSession sourceA = await CgSession.OpenAsync("cg-a", "cg-product", readByProduct: false, key);
        await using CgSession sourceB = await CgSession.OpenAsync("cg-b", "cg-product", readByProduct: false, key);
        await using CgSession product = await CgSession.OpenAsync("unused", "cg-product", readByProduct: true, key);
        await sourceA.ResetAsync();
        await sourceB.ResetAsync();
        try
        {
            CodeNode onlyA = sourceA.Node("OnlyA.Run()", "OnlyA", "ClassA", "Manager");
            CodeNode onlyB = sourceB.Node("OnlyB.Run()", "OnlyB", "ClassB", "Service");
            CodeNode sharedA = sourceA.Node("Shared.Run()", "SharedA", "ClassA", "Manager");
            CodeNode sharedB = sourceB.Node("Shared.Run()", "SharedB", "ClassB", "Service");
            await sourceA.Repository.SaveExtractionAsync([onlyA, sharedA], [], [], [], fullBuild: true);
            await sourceB.Repository.SaveExtractionAsync([onlyB, sharedB], [], [], [], fullBuild: true);

            Assert.Equal("cg-a", (await product.Repository.FindMethodsAsync("OnlyA")).Single().SourceId);
            Assert.Equal("cg-b", (await product.Repository.FindMethodsAsync("OnlyB")).Single().SourceId);
            await Assert.ThrowsAsync<InvalidOperationException>
            (
                () => product.Repository.GetMethodAsync("Shared.Run()")
            );
            CodeNode? picked = await product.Repository.GetMethodAsync("Shared.Run()", "cg-b");
            Assert.Equal("SharedB", picked?.Name);
            Assert.Equal("cg-b", picked?.SourceId);
        }
        finally
        {
            await sourceA.ResetAsync();
            await sourceB.ResetAsync();
        }
    }

    [SkippableFact]
    public async Task Product_read_finds_web1_portal_and_contractor_portal()
    {
        (string? connectionString, string? encryptionKey) = CgSession.FindSettings();
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "CodeGraph connection string was not found.");
        Skip.If(string.IsNullOrWhiteSpace(encryptionKey), "CodeGraph encryption key was not found.");
        CodeGraphRepository repository = new
        (
            Options.Create
            (
                new CodeGraphOptions
                {
                    ConnectionString = connectionString!,
                    EncryptionKey = encryptionKey!,
                    ProductId = "acme",
                    SourceId = "web1",
                    ReadByProduct = true
                }
            )
        );

        CodeNode acmeNode = (await repository.FindMethodsAsync("GetContractorCompanyDetails"))
            .First(node => node.SourceId == "web1");
        CodeNode portalNode = (await repository.FindMethodsAsync("clsContractorStandingReport"))
            .First(node => node.SourceId == "portal");
        CodeNode contractorNode = (await repository.FindMethodsAsync("GetStatusForCustomFormById"))
            .First(node => node.SourceId == "contractor-portal" && node.Name == "GetStatusForCustomFormById");

        Assert.Equal("web1", acmeNode.SourceId);
        Assert.Equal("portal", portalNode.SourceId);
        Assert.Equal("contractor-portal", contractorNode.SourceId);

        CodeNode? detail = await repository.GetMethodAsync(contractorNode.MethodId, contractorNode.SourceId);
        Assert.Equal("GetStatusForCustomFormById", detail?.Name);
        IReadOnlyList<GraphNodeResult> callees = await repository.TraverseAsync
        (
            contractorNode.MethodId,
            depth: 1,
            callers: false,
            sourceId: contractorNode.SourceId
        );
        Assert.Contains(callees, node => node.Name == "GetAllCustomFormsToProjectMapping");
    }

    private sealed class CgSession : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly string _sourceId;

        private CgSession
        (
            string connectionString,
            string sourceId,
            CodeGraphRepository repository,
            CodeGraphProtector protector
        )
        {
            _connectionString = connectionString;
            _sourceId = sourceId;
            Repository = repository;
            Protector = protector;
        }

        public CodeGraphRepository Repository { get; }

        public CodeGraphProtector Protector { get; }

        public static async Task<CgSession> OpenAsync
        (
            string sourceId = SourceId,
            string productId = "acme",
            bool readByProduct = false,
            string? encryptionKey = null
        )
        {
            string? connectionString = FindConnectionString();
            Skip.If(string.IsNullOrWhiteSpace(connectionString), "CodeGraph connection string was not found.");

            bool ready = false;
            try
            {
                await using SqlConnection connection = new(connectionString);
                await connection.OpenAsync();
                int? width = await connection.ExecuteScalarAsync<int?>("SELECT COL_LENGTH(N'dbo.Nodes', N'Payload');");
                ready = width is not null;
            }
            catch (Exception exception) when (exception is not SkipException)
            {
                Skip.If(true, "CodeGraph SQL is not reachable.");
            }

            Skip.IfNot(ready, "dbo.Nodes.Payload is missing. Run sql/AlterCodeGraph.sql.");
            string key = string.IsNullOrWhiteSpace(encryptionKey)
                ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                : encryptionKey;
            CodeGraphOptions options = new()
            {
                ConnectionString = connectionString!,
                EncryptionKey = key,
                ProductId = productId,
                SourceId = sourceId,
                ReadByProduct = readByProduct
            };
            return new CgSession
            (
                connectionString!,
                sourceId,
                new CodeGraphRepository(Options.Create(options)),
                CodeGraphProtector.Create(key)
            );
        }

        public static (string? ConnectionString, string? EncryptionKey) FindSettings()
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "appsettings.json")))
            {
                dir = dir.Parent;
            }

            if (dir is null)
            {
                return (null, null);
            }

            IConfiguration config = new ConfigurationBuilder()
                .SetBasePath(dir.FullName)
                .AddJsonFile("appsettings.json", optional: false)
                .AddJsonFile("appsettings.Local.json", optional: true)
                .Build();
            return (config["CodeGraph:ConnectionString"], config["CodeGraph:EncryptionKey"]);
        }

        public CodeNode PayrollNode()
        {
            return Node("Payroll.Get()", "Payroll", "PayrollService", "Service", "/payroll", "src/payroll.cs", "secret summary");
        }

        public CodeNode Node
        (
            string methodId,
            string name,
            string className,
            string layer,
            string? route = null,
            string? file = null,
            string? summary = null
        )
        {
            return new CodeNode
            (
                methodId,
                name,
                className,
                "Acme",
                layer,
                file ?? "File.cs",
                4,
                8,
                summary,
                "hash",
                DateTime.UtcNow,
                true,
                "Method",
                route,
                "acme",
                SourceId,
                null
            );
        }

        public async Task ResetAsync()
        {
            await using SqlConnection connection = new(_connectionString);
            await connection.ExecuteAsync
            (
                """
                DELETE FROM dbo.Edges WHERE SourceId = @SourceId;
                DELETE FROM dbo.Nodes WHERE SourceId = @SourceId;
                """,
                new { SourceId = _sourceId }
            );
        }

        public async Task InsertLegacyAsync()
        {
            await using SqlConnection connection = new(_connectionString);
            await connection.ExecuteAsync
            (
                """
                INSERT dbo.Nodes
                    (MethodId, Name, ClassName, Namespace, Layer, FilePath, BodyHash, LastSeen, Active, ProductId, SourceId)
                VALUES
                    ('legacy-plain', 'VisibleName', 'VisibleClass', 'Visible.Namespace', 'Manager',
                     'C:\secret\file.cs', REPLICATE('a', 64), SYSUTCDATETIME(), 1, 'acme', @SourceId);
                """,
                new { SourceId }
            );
        }

        public async Task<int> CountLegacyAsync()
        {
            await using SqlConnection connection = new(_connectionString);
            return await connection.ExecuteScalarAsync<int>
            (
                "SELECT COUNT(1) FROM dbo.Nodes WHERE SourceId = @SourceId AND MethodId = 'legacy-plain';",
                new { SourceId }
            );
        }

        public async Task<StoredNode> ReadSingleNodeAsync()
        {
            await using SqlConnection connection = new(_connectionString);
            return await connection.QuerySingleAsync<StoredNode>
            (
                """
                SELECT MethodId, Name, ClassName, Summary, FilePath, RoutePath, Payload
                FROM dbo.Nodes
                WHERE SourceId = @SourceId;
                """,
                new { SourceId }
            );
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        private static string? FindConnectionString()
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "appsettings.json")))
            {
                dir = dir.Parent;
            }

            if (dir is null)
            {
                return null;
            }

            IConfiguration config = new ConfigurationBuilder()
                .SetBasePath(dir.FullName)
                .AddJsonFile("appsettings.json", optional: false)
                .AddJsonFile("appsettings.Local.json", optional: true)
                .Build();
            return config["CodeGraph:ConnectionString"];
        }
    }

    private sealed class StoredNode
    {
        public string MethodId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string ClassName { get; set; } = string.Empty;

        public string? Summary { get; set; }

        public string FilePath { get; set; } = string.Empty;

        public string? RoutePath { get; set; }

        public byte[]? Payload { get; set; }
    }
}
