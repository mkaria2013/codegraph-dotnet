using System.Security.Cryptography;
using CodeGraph.Shared;
using Microsoft.Extensions.Options;
using Xunit;

namespace CodeGraph.Tests;

public class CodeGraphProtectorTests
{
    private const string SampleId = "Acme.Business.Payroll.GetPayroll()";
    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private static readonly string OtherKey = Convert.ToBase64String(Enumerable.Repeat((byte)8, 32).ToArray());

    [Fact]
    public void Round_trip_keeps_null_fields()
    {
        CodeGraphProtector protector = CodeGraphProtector.Create(Key);
        NodePayload payload = new
        (
            SampleId,
            "GetPayroll",
            "Payroll",
            "Acme.Business",
            "Manager",
            "Payroll.cs",
            null,
            null,
            null,
            "abc",
            null,
            null,
            null
        );

        NodePayload decrypted = protector.Decrypt(protector.Encrypt(payload));

        Assert.Equal(payload, decrypted);
    }

    [Fact]
    public void Round_trip_keeps_unicode_and_long_signature()
    {
        CodeGraphProtector protector = CodeGraphProtector.Create(Key);
        NodePayload payload = new
        (
            new string('M', 4000),
            "取引先",
            "Héllo",
            "Acme.業務",
            "Manager",
            "C:\\契約\\file.cs",
            10,
            40,
            "héllo 😀",
            new string('h', 64),
            "Method",
            "/契約",
            "prime"
        );

        NodePayload decrypted = protector.Decrypt(protector.Encrypt(payload));

        Assert.Equal(payload, decrypted);
    }

    [Fact]
    public void Same_node_changes_ciphertext_and_keeps_method_hash()
    {
        CodeGraphProtector protector = CodeGraphProtector.Create(Key);
        CodeGraphProtector again = CodeGraphProtector.Create(Key);
        NodePayload payload = Sample();

        byte[] first = protector.Encrypt(payload);
        byte[] second = protector.Encrypt(payload);

        Assert.False(first.AsSpan().SequenceEqual(second));
        Assert.Equal(protector.MethodIdKey(SampleId), again.MethodIdKey(SampleId));
        Assert.Equal(-1, first.AsSpan().IndexOf("PayrollSecret"u8));
    }

    [Fact]
    public void Hashes_are_stable_and_separated_by_purpose()
    {
        CodeGraphProtector protector = CodeGraphProtector.Create(Key);
        CodeGraphProtector other = CodeGraphProtector.Create(OtherKey);

        Assert.True(protector.MethodIdHash("Manager").AsSpan().SequenceEqual(protector.MethodIdHash("Manager")));
        Assert.False(protector.MethodIdHash("Manager").AsSpan().SequenceEqual(protector.LayerKey("Manager")));
        Assert.False(protector.LayerKey("Manager").AsSpan().SequenceEqual(protector.EdgeTypeKey("Manager")));
        Assert.False(protector.MethodIdHash(SampleId).AsSpan().SequenceEqual(other.MethodIdHash(SampleId)));
        Assert.Equal("calls", protector.ResolveEdgeType(protector.EdgeTypeKey("calls")));
        Assert.Equal("executes", protector.ResolveEdgeType(protector.EdgeTypeKey("executes")));
        Assert.Equal("writes", protector.ResolveEdgeType(protector.EdgeTypeKey("writes")));
        Assert.Null(protector.ResolveEdgeType(new byte[32]));
        Assert.ThrowsAny<CryptographicException>(() => protector.ResolveEdgeType([]));
    }

    [Fact]
    public void Tampered_payloads_fail_closed()
    {
        CodeGraphProtector protector = CodeGraphProtector.Create(Key);
        byte[] payload = protector.Encrypt(Sample());
        byte[] flipped = payload.ToArray();
        flipped[^1] ^= 0xFF;
        byte[] unknownVersion = payload.ToArray();
        unknownVersion[0] = 9;

        Assert.ThrowsAny<CryptographicException>(() => CodeGraphProtector.Create(OtherKey).Decrypt(payload));
        Assert.ThrowsAny<CryptographicException>(() => protector.Decrypt(flipped));
        Assert.ThrowsAny<CryptographicException>(() => protector.Decrypt(payload[..10]));
        Assert.ThrowsAny<CryptographicException>(() => protector.Decrypt(unknownVersion));
    }

    [Fact]
    public void Missing_or_short_key_throws_before_use()
    {
        Assert.Throws<InvalidOperationException>(() => CodeGraphProtector.Create(""));
        Assert.Throws<InvalidOperationException>(() => CodeGraphProtector.Create("not-base64"));
        Assert.Throws<InvalidOperationException>(() => CodeGraphProtector.Create(Convert.ToBase64String(new byte[16])));
        Assert.Throws<InvalidOperationException>
        (
            () => new CodeGraphRepository
            (
                Options.Create
                (
                    new CodeGraphOptions
                    {
                        ConnectionString = "Server=localhost;Database=CodeGraph;",
                        EncryptionKey = ""
                    }
                )
            )
        );
    }

    private static NodePayload Sample()
    {
        return new NodePayload
        (
            SampleId,
            "PayrollSecret",
            "Payroll",
            "Acme.Business",
            "Manager",
            "Payroll.cs",
            1,
            2,
            "summary",
            "hash",
            "Method",
            "/payroll",
            null
        );
    }
}
