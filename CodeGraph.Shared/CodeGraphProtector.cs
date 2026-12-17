using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeGraph.Shared;

/// <summary>
/// Encrypts node payloads and derives lookup hashes for the CodeGraph tables.
/// </summary>
public sealed class CodeGraphProtector
{
    private const byte PayloadVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int HeaderSize = 1 + NonceSize + TagSize;

    private static readonly string[] EdgeTypes =
    [
        "calls",
        "implements",
        "http",
        "route",
        "renders",
        "contains",
        "references",
        "executes",
        "reads",
        "writes",
        "joins"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly byte[] _aesKey;
    private readonly byte[] _hmacKey;

    private CodeGraphProtector(byte[] aesKey, byte[] hmacKey)
    {
        _aesKey = aesKey;
        _hmacKey = hmacKey;
    }

    /// <summary>
    /// Builds a protector from a base64 32-byte key, or throws before any database write.
    /// </summary>
    public static CodeGraphProtector Create(string? encryptionKey)
    {
        if (string.IsNullOrWhiteSpace(encryptionKey))
        {
            throw new InvalidOperationException("CodeGraph:EncryptionKey is required.");
        }

        byte[] master;
        try
        {
            master = Convert.FromBase64String(encryptionKey);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException
            (
                "CodeGraph:EncryptionKey must be a base64-encoded 32-byte key.",
                exception
            );
        }

        if (master.Length != KeySize)
        {
            throw new InvalidOperationException("CodeGraph:EncryptionKey must be a base64-encoded 32-byte key.");
        }

        byte[] aesKey = HKDF.DeriveKey
        (
            hashAlgorithmName: HashAlgorithmName.SHA256,
            ikm: master,
            outputLength: KeySize,
            salt: null,
            info: "codegraph-aes-v1"u8.ToArray()
        );
        byte[] hmacKey = HKDF.DeriveKey
        (
            hashAlgorithmName: HashAlgorithmName.SHA256,
            ikm: master,
            outputLength: KeySize,
            salt: null,
            info: "codegraph-hmac-v1"u8.ToArray()
        );
        CryptographicOperations.ZeroMemory(master);
        return new CodeGraphProtector(aesKey, hmacKey);
    }

    /// <summary>
    /// Encrypts the readable fields. Each call uses a new nonce, so ciphertext changes.
    /// </summary>
    public byte[] Encrypt(NodePayload payload)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] tag = new byte[TagSize];
        byte[] cipher = new byte[plaintext.Length];
        using AesGcm aes = new(_aesKey, TagSize);
        aes.Encrypt(nonce, plaintext, cipher, tag);

        byte[] stored = new byte[HeaderSize + cipher.Length];
        stored[0] = PayloadVersion;
        nonce.CopyTo(stored, 1);
        tag.CopyTo(stored, 1 + NonceSize);
        cipher.CopyTo(stored, HeaderSize);
        return stored;
    }

    /// <summary>
    /// Encrypts the readable fields of a graph node.
    /// </summary>
    public byte[] EncryptNode(CodeNode node)
    {
        return Encrypt(NodePayload.From(node));
    }

    /// <summary>
    /// Decrypts a payload. A wrong key, flipped byte, or unknown version fails closed.
    /// </summary>
    public NodePayload Decrypt(byte[] payload)
    {
        if (payload is null || payload.Length < HeaderSize)
        {
            throw new CryptographicException("CodeGraph payload is truncated.");
        }

        if (payload[0] != PayloadVersion)
        {
            throw new CryptographicException("CodeGraph payload version is not supported.");
        }

        byte[] nonce = payload[1..(1 + NonceSize)];
        byte[] tag = payload[(1 + NonceSize)..HeaderSize];
        byte[] cipher = payload[HeaderSize..];
        byte[] plaintext = new byte[cipher.Length];
        using AesGcm aes = new(_aesKey, TagSize);
        aes.Decrypt(nonce, cipher, tag, plaintext);
        try
        {
            return JsonSerializer.Deserialize<NodePayload>(plaintext, JsonOptions)
                ?? throw new CryptographicException("CodeGraph payload was empty.");
        }
        catch (JsonException exception)
        {
            throw new CryptographicException("CodeGraph payload could not be read.", exception);
        }
    }

    /// <summary>
    /// Returns the HMAC used to compare method identifiers.
    /// </summary>
    public byte[] MethodIdHash(string methodId)
    {
        return Hash("method-id", methodId);
    }

    /// <summary>
    /// Returns the hex HMAC stored in MethodId, CallerId, and CalleeId.
    /// </summary>
    public string MethodIdKey(string methodId)
    {
        return Convert.ToHexString(MethodIdHash(methodId));
    }

    /// <summary>
    /// Returns the HMAC stored in LayerKey.
    /// </summary>
    public byte[] LayerKey(string layer)
    {
        return Hash("layer", layer);
    }

    /// <summary>
    /// Returns the HMAC stored in EdgeTypeKey.
    /// </summary>
    public byte[] EdgeTypeKey(string edgeType)
    {
        return Hash("edge-type", edgeType);
    }

    /// <summary>
    /// Resolves a stored edge-type HMAC back to the closed set of edge labels.
    /// </summary>
    public string? ResolveEdgeType(byte[] edgeTypeKey)
    {
        if (edgeTypeKey is null || edgeTypeKey.Length != KeySize)
        {
            throw new CryptographicException("Edge type key is missing.");
        }

        foreach (string edgeType in EdgeTypes)
        {
            byte[] candidate = EdgeTypeKey(edgeType);
            if (CryptographicOperations.FixedTimeEquals(edgeTypeKey, candidate))
            {
                return edgeType;
            }
        }

        return null;
    }

    private byte[] Hash(string purpose, string value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        byte[] message = Encoding.UTF8.GetBytes(purpose + "\n" + value);
        return HMACSHA256.HashData(_hmacKey, message);
    }
}
