namespace CodeGraph.Shared;

/// <summary>
/// Raised when stored nodes are still readable plaintext and must be rebuilt with --full.
/// </summary>
public sealed class CodeGraphLegacyPlaintextException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception operators see when the index has not been encrypted yet.
    /// </summary>
    public CodeGraphLegacyPlaintextException()
        : base("CodeGraph nodes are not encrypted. Run sql/AlterCodeGraph.sql if needed, then rerun the extractor with --full.")
    {
    }
}
