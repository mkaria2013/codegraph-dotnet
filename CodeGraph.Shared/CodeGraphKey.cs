namespace CodeGraph.Shared;

/// <summary>
/// Finds the base64 encryption key for the SQL modes. The repo holds no key.
/// </summary>
public static class CodeGraphKey
{
    public const string EnvironmentVariable = "CODEGRAPH_ENCRYPTION_KEY";

    /// <summary>
    /// Returns the configured key (CodeGraph:EncryptionKey), or the env var CODEGRAPH_ENCRYPTION_KEY.
    /// Returns an empty string when neither is set. The publish mode does not need a key.
    /// </summary>
    public static string Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        return Environment.GetEnvironmentVariable(EnvironmentVariable)?.Trim() ?? string.Empty;
    }
}
