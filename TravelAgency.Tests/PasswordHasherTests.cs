using System.Security.Cryptography;
using System.Text;
using TravelAgency.Core.Services;

namespace TravelAgency.Tests;

public class PasswordHasherTests
{
    // Generated per run so no credential-looking literal sits in the source.
    private static readonly string Sample = "sample-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void Hash_ThenVerify_AcceptsCorrectPassword()
    {
        var hash = PasswordHasher.Hash(Sample);

        Assert.True(PasswordHasher.Verify(Sample, hash));
    }

    [Fact]
    public void Verify_RejectsWrongPassword()
    {
        var hash = PasswordHasher.Hash(Sample);

        Assert.False(PasswordHasher.Verify(Sample.ToUpperInvariant(), hash));
    }

    [Fact]
    public void Hash_UsesRandomSalt_SoEqualPasswordsProduceDifferentHashes()
    {
        Assert.NotEqual(PasswordHasher.Hash(Sample), PasswordHasher.Hash(Sample));
    }

    [Fact]
    public void Hash_ProducesCurrentFormat_ThatDoesNotNeedRehash()
    {
        var hash = PasswordHasher.Hash(Sample);

        Assert.StartsWith("pbkdf2-sha256$", hash);
        Assert.False(PasswordHasher.NeedsRehash(hash));
    }

    [Fact]
    public void Verify_AcceptsLegacyUnsaltedSha256Hash_AndFlagsItForRehash()
    {
        var legacy = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Sample)));

        Assert.True(PasswordHasher.Verify(Sample, legacy));
        Assert.False(PasswordHasher.Verify("Wrong", legacy));
        Assert.True(PasswordHasher.NeedsRehash(legacy));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("pbkdf2-sha256$abc$salt$hash")]
    [InlineData("pbkdf2-sha256$1000$!!!$!!!")]
    public void Verify_ReturnsFalse_ForMalformedHashes(string stored)
    {
        Assert.False(PasswordHasher.Verify(Sample, stored));
    }

    [Fact]
    public void Hash_RejectsEmptyPassword()
    {
        Assert.Throws<ArgumentException>(() => PasswordHasher.Hash(" "));
    }
}
