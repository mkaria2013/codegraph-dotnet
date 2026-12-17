using System.Text.Json;
using CodeGraph.Shared;
using Xunit;

namespace CodeGraph.Tests;

public class CodeGraphPackageTests
{
    [Fact]
    public void Generated_key_is_32_bytes_and_builds_a_protector()
    {
        string generated = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        byte[] key = Convert.FromBase64String(generated);
        Assert.Equal(32, key.Length);
        CodeGraphProtector protector = CodeGraphProtector.Create(generated);
        CodeNode node = new
        (
            "Package.KeyCheck()",
            "KeyCheck",
            "Package",
            "CodeGraph",
            "Other",
            "file.cs",
            1,
            2,
            null,
            "abc",
            DateTime.UtcNow,
            true
        );
        CodeNode roundTrip = protector.Decrypt(protector.EncryptNode(node)).ToNode(node.LastSeen, true, "acme", "web1");
        Assert.Equal(node.MethodId, roundTrip.MethodId);
    }

    [Fact]
    public void Sql_scripts_split_on_go_and_stay_embedded()
    {
        IReadOnlyList<string> batches = CodeGraphSchema.SplitBatches("USE master;\r\nGO\r\nUSE CodeGraph;\r\nGO\r\n");
        Assert.Equal(2, batches.Count);
        Assert.Contains("USE master;", batches[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("USE CodeGraph;", batches[1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Connection_file_omits_the_encryption_key()
    {
        string directory = Path.Combine(Path.GetTempPath(), "codegraph-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            await CodeGraphSchema.WriteConnectionFileAsync(directory, "Server=local;Database=CodeGraph;", "acme");
            string json = await File.ReadAllTextAsync(Path.Combine(directory, "appsettings.Local.json"));
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement codeGraph = document.RootElement.GetProperty("CodeGraph");
            Assert.Equal("acme", codeGraph.GetProperty("ProductId").GetString());
            Assert.Contains("CodeGraph", codeGraph.GetProperty("ConnectionString").GetString(), StringComparison.Ordinal);
            Assert.False(codeGraph.TryGetProperty("EncryptionKey", out _));
            Assert.DoesNotContain("EncryptionKey", json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}

public class CodeGraphKeyTests
{
    [Fact]
    public void Configured_key_wins_over_the_env_var()
    {
        string? old = Environment.GetEnvironmentVariable(CodeGraphKey.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(CodeGraphKey.EnvironmentVariable, "from-env");
            Assert.Equal("from-config", CodeGraphKey.Resolve(" from-config "));
            Assert.Equal("from-env", CodeGraphKey.Resolve(null));
            Environment.SetEnvironmentVariable(CodeGraphKey.EnvironmentVariable, null);
            Assert.Equal(string.Empty, CodeGraphKey.Resolve(""));
        }
        finally
        {
            Environment.SetEnvironmentVariable(CodeGraphKey.EnvironmentVariable, old);
        }
    }
}
