using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeGraph.Extractor.Publish;
using CodeGraph.Shared;
using Xunit;

namespace CodeGraph.Tests;

public class PublishTests
{
    private static PublishGraph SampleGraph(int nodeCount)
    {
        List<GraphNodeDto> nodes = Enumerable.Range(0, nodeCount)
            .Select(i => new GraphNodeDto($"N.M{i}()", $"M{i}", "N", "Ns", "Service", "Method", $"src/F{i % 7}.cs", 1, 9, null, null, new string('x', 200), "ABC"))
            .ToList();
        List<GraphEdgeDto> edges = Enumerable.Range(1, nodeCount - 1)
            .Select(i => new GraphEdgeDto($"N.M{i - 1}()", $"N.M{i}()", "calls"))
            .ToList();
        GraphCommitDto commit = new("abc", "Ann", "2026-01-01T00:00:00+00:00", "Fix ABC-12", ["ABC-12"], ["src/F1.cs"], ["N.M1()"]);
        return new PublishGraph
        (
            new GraphMetaDto("shop", "shop-web", "Shop.sln", "main", "2026-01-01T00:00:00Z", "CodeGraph 1.0.0", new GraphCountsDto(nodes.Count, edges.Count, 1)),
            nodes,
            edges,
            [commit]
        );
    }

    [Fact]
    public void Mapper_uses_relative_forward_slash_paths_and_contract_layers()
    {
        string root = Path.Combine(Path.GetTempPath(), "sol");
        CodeNode node = new
        (
            "A.B()", "B", "A", "Ns", "StoredProcedure", Path.Combine(root, "src", "A.cs"),
            3, 5, null, "H", DateTime.UtcNow, true, "StoredProcedure", RoutePath: "/x", Role: null
        );
        GraphNodeDto dto = ContractMapper.Map(node, root);
        Assert.Equal("src/A.cs", dto.File);
        Assert.Equal("Procedure", dto.Layer);
        Assert.Equal("Procedure", dto.Kind);
        Assert.Equal("/x", dto.Route);
        string json = JsonSerializer.Serialize(dto, PublishJson.Options);
        Assert.Contains("\"lineEnd\":5", json);
        Assert.Contains("\"cls\":\"A\"", json);
        Assert.Equal(string.Empty, ContractMapper.RelativePath(root, ""));
    }

    [Fact]
    public void Chunks_stay_below_the_limit_and_chunk_zero_has_the_meta()
    {
        PublishGraph graph = SampleGraph(6000);
        IReadOnlyList<byte[]> bodies = ChunkBuilder.Build(graph, "id-1", 100 * 1024);
        Assert.True(bodies.Count > 3);
        int nodes = 0, edges = 0, commits = 0;
        for (int index = 0; index < bodies.Count; index++)
        {
            Assert.True(bodies[index].Length <= 100 * 1024);
            using JsonDocument document = JsonDocument.Parse(bodies[index]);
            JsonElement root = document.RootElement;
            Assert.Equal(1, root.GetProperty("protocol").GetInt32());
            Assert.Equal("id-1", root.GetProperty("uploadId").GetString());
            Assert.Equal("shop-web", root.GetProperty("sourceId").GetString());
            Assert.Equal(index, root.GetProperty("index").GetInt32());
            Assert.Equal(bodies.Count, root.GetProperty("total").GetInt32());
            Assert.Equal(index == 0, root.TryGetProperty("meta", out _));
            nodes += root.TryGetProperty("nodes", out JsonElement n) ? n.GetArrayLength() : 0;
            edges += root.TryGetProperty("edges", out JsonElement e) ? e.GetArrayLength() : 0;
            commits += root.TryGetProperty("commits", out JsonElement c) ? c.GetArrayLength() : 0;
        }

        Assert.Equal((6000, 5999, 1), (nodes, edges, commits));
    }

    [Theory]
    [InlineData(2 * 1024 * 1024)]
    [InlineData(512 * 1024)]
    [InlineData(256 * 1024)]
    public void Graph_of_80000_nodes_is_split_in_chunks_within_the_limit(int limit)
    {
        const int nodeCount = 80000;
        List<GraphNodeDto> nodes = Enumerable.Range(0, nodeCount)
            .Select(i => new GraphNodeDto(
                $"Acme.Shop.Web.Area{i % 40}.Services.Area{i % 40}Service{i / 8}.Handle{i % 8}Async(System.Threading.CancellationToken,Acme.Shop.Core.Entities.Item{i % 97}Spec)",
                $"Handle{i % 8}Async", $"Acme.Shop.Web.Area{i % 40}.Services.Area{i % 40}Service{i / 8}", $"Acme.Shop.Web.Area{i % 40}.Services",
                "Service", "Method", $"src/Area{i % 40}/Services/Area{i % 40}Service{i / 8}.cs", 10 + i % 90, 20 + i % 90,
                i % 5 == 0 ? $"/Area{i % 40}/Service{i / 8}" : null, null, i % 3 == 0 ? $"Handles step {i % 8} of the flow for item {i}." : null,
                "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF"))
            .ToList();
        List<GraphEdgeDto> edges = Enumerable.Range(0, nodeCount * 6 / 5)
            .Select(i => new GraphEdgeDto(nodes[i % nodeCount].Id, nodes[(i * 7 + 1) % nodeCount].Id, "calls"))
            .ToList();
        List<GraphCommitDto> commits = Enumerable.Range(0, 300)
            .Select(i => new GraphCommitDto($"{i:x40}", "Ann", "2026-01-01T00:00:00+00:00", $"SHOP-{i}: change", [$"SHOP-{i}"], [nodes[i].File], [nodes[i].Id, nodes[i + 1].Id]))
            .ToList();
        PublishGraph graph = new(
            new GraphMetaDto("shop", "shop-web", "Shop.sln", "main", "2026-01-01T00:00:00Z", "CodeGraph 1.0.0", new GraphCountsDto(nodeCount, edges.Count, commits.Count)),
            nodes, edges, commits);

        IReadOnlyList<byte[]> bodies = ChunkBuilder.Build(graph, "id-80k", limit);

        Assert.InRange(bodies.Count, 1, ChunkBuilder.MaxChunks);
        Assert.All(bodies, body => Assert.True(body.Length <= limit));
        int n = 0, e = 0, c = 0;
        foreach (byte[] body in bodies)
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            n += root.TryGetProperty("nodes", out JsonElement nodeArray) ? nodeArray.GetArrayLength() : 0;
            e += root.TryGetProperty("edges", out JsonElement edgeArray) ? edgeArray.GetArrayLength() : 0;
            c += root.TryGetProperty("commits", out JsonElement commitArray) ? commitArray.GetArrayLength() : 0;
        }

        Assert.Equal((nodeCount, edges.Count, 300), (n, e, c));
    }

    [Fact]
    public void Default_limit_is_two_MiB_and_a_small_graph_is_one_chunk()
    {
        IReadOnlyList<byte[]> bodies = ChunkBuilder.Build(SampleGraph(10), "id-2");
        Assert.Single(bodies);
        Assert.Equal(2 * 1024 * 1024, ChunkBuilder.MaxChunkBytes);
    }

    [Fact]
    public void Signature_is_sha256_hmac_in_lowercase_hex()
    {
        // Known value: HMAC-SHA256(key="key", "The quick brown fox jumps over the lazy dog").
        string signature = ChunkUploader.Sign("key", Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog"));
        Assert.Equal("sha256=f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8", signature);
    }

    private sealed class FakeHandler(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private int _calls;

        public List<(string Signature, int Length)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content!.ReadAsByteArrayAsync(cancellationToken).Result;
            Requests.Add((request.Headers.GetValues(ChunkUploader.SignatureHeader).Single(), body.Length));
            HttpStatusCode status = statuses[Math.Min(_calls++, statuses.Length - 1)];
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{\"ok\":true}") });
        }
    }

    [Fact]
    public async Task Upload_retries_503_three_times_with_2_4_8_second_waits_then_works()
    {
        FakeHandler handler = new(HttpStatusCode.ServiceUnavailable, HttpStatusCode.TooManyRequests, HttpStatusCode.BadGateway, HttpStatusCode.OK);
        List<int> waits = [];
        ChunkUploader uploader = new(new HttpClient(handler), "http://x/u", "s3cret", _ => { }, retry => { waits.Add((int)Math.Pow(2, retry)); return TimeSpan.Zero; });
        string response = await uploader.UploadAsync([Encoding.UTF8.GetBytes("{}")]);
        Assert.Equal("{\"ok\":true}", response);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal([2, 4, 8], waits);
        Assert.All(handler.Requests, request => Assert.Equal(ChunkUploader.Sign("s3cret", Encoding.UTF8.GetBytes("{}")), request.Signature));
    }

    [Fact]
    public async Task Upload_gives_up_after_three_retries_and_does_not_retry_401()
    {
        FakeHandler always503 = new(HttpStatusCode.ServiceUnavailable);
        ChunkUploader failing = new(new HttpClient(always503), "http://x/u", "s", _ => { }, _ => TimeSpan.Zero);
        await Assert.ThrowsAsync<UploadRejectedException>(() => failing.UploadAsync([[1]]));
        Assert.Equal(4, always503.Requests.Count);

        FakeHandler unauthorized = new(HttpStatusCode.Unauthorized);
        ChunkUploader rejected = new(new HttpClient(unauthorized), "http://x/u", "s", _ => { }, _ => TimeSpan.Zero);
        await Assert.ThrowsAsync<UploadRejectedException>(() => rejected.UploadAsync([[1]]));
        Assert.Single(unauthorized.Requests);
    }

    [Fact]
    public async Task Log_never_contains_the_secret()
    {
        FakeHandler handler = new(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        List<string> log = [];
        ChunkUploader uploader = new(new HttpClient(handler), "http://x/u", "TOP-SECRET-VALUE", log.Add, _ => TimeSpan.Zero);
        await uploader.UploadAsync([[1, 2]]);
        Assert.DoesNotContain(log, line => line.Contains("TOP-SECRET-VALUE", StringComparison.Ordinal));
    }

    [Fact]
    public void Overlap_and_issue_key_helpers_work()
    {
        List<GitHistory.MemberSpan> members = [new("a", 1, 10), new("b", 11, 20), new("c", 30, 40)];
        Assert.Equal(["a", "b"], GitHistory.Overlapping(members, [(10, 11)]).ToList());
        Assert.Equal(["c"], GitHistory.Overlapping(members, [(40, 50)]).ToList());
        Assert.Empty(GitHistory.Overlapping(members, [(21, 29)]));
        Assert.Equal(["ABC-12", "X_Y-7"], GitHistory.FindIssueKeys("ABC-12 and x-1 and X_Y-7, ABC-12"));
    }

    [Fact]
    public void Git_history_maps_hunks_to_methods_and_ignores_emails()
    {
        string directory = Path.Combine(Path.GetTempPath(), "cg-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            if (!Git(directory, "init", "-q"))
            {
                return; // git is not installed
            }

            Directory.CreateDirectory(Path.Combine(directory, "src"));
            string file = Path.Combine(directory, "src", "A.cs");
            File.WriteAllText(file, string.Join("\n", Enumerable.Range(1, 20).Select(i => $"// line {i}")) + "\n");
            Git(directory, "add", "-A");
            Git(directory, "commit", "-q", "-m", "First commit");
            File.WriteAllText(file, File.ReadAllText(file).Replace("// line 15", "// changed 15"));
            Git(directory, "add", "-A");
            Git(directory, "commit", "-q", "-m", "ABC-5 change line 15", "-m", "body text");

            List<GraphNodeDto> nodes =
            [
                new("A.One()", "One", "A", "N", "Other", "Method", "src/A.cs", 1, 10, null, null, null, "h"),
                new("A.Two()", "Two", "A", "N", "Other", "Method", "src/A.cs", 12, 18, null, null, null, "h"),
                new("A", "A", "A", "N", "Other", "Type", "src/A.cs", 1, 20, null, null, null, "h")
            ];
            IReadOnlyList<GraphCommitDto> commits = GitHistory.Read(directory, 300, nodes);
            Assert.Equal(2, commits.Count);
            Assert.Equal("ABC-5 change line 15", commits[0].Message);
            Assert.Equal(["ABC-5"], commits[0].IssueKeys);
            Assert.Equal(["src/A.cs"], commits[0].Files);
            Assert.Equal(["A.Two()"], commits[0].Methods);
            Assert.Equal("CodeGraph Team", commits[0].Author);
            Assert.DoesNotContain("@", JsonSerializer.Serialize(commits));
            Assert.Single(GitHistory.Read(directory, 1, nodes));
            Assert.Empty(GitHistory.Read(Path.GetTempPath() + "no-such-folder-" + Guid.NewGuid().ToString("N"), 10, nodes));
        }
        finally
        {
            foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    private static bool Git(string directory, params string[] args)
    {
        ProcessStartInfo start = new("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string value in new[] { "-c", "user.name=CodeGraph Team", "-c", "user.email=team@example.com", "-c", "commit.gpgsign=false" }.Concat(args))
        {
            start.ArgumentList.Add(value);
        }

        try
        {
            using Process? process = Process.Start(start);
            process!.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
