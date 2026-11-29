using AeroGuard.Business.Security;

namespace AeroGuard.Api.Tests;

// Pure rule checks (no host, no database): D56-A1 password policy (25 Nov 2026) and the Gmail rule of the password-change popup.
public class PasswordAndGmailRulesTests
{
    [Theory]
    [InlineData("Vq7!zmbt", true)]                      // 8 characters with every class: the minimum
    [InlineData("Vq7!zmb", false)]                      // 7 characters: too short
    [InlineData("vq7!zmbt", false)]                     // no uppercase
    [InlineData("VQ7!ZMBT", false)]                     // no lowercase
    [InlineData("Vqx!zmbt", false)]                     // no number
    [InlineData("Vq7xzmbt", false)]                     // no special character
    [InlineData("Vq7 zmbt", false)]                     // a space is allowed but is not a special character
    [InlineData("Vq7é zmbt", false)]                    // non-ASCII letters do not count as special either
    [InlineData("Correct-Horse-Battery-Staple-01", true)] // long passphrase
    [InlineData("Glacier Tram 7 forge!", true)]         // spaces are allowed
    [InlineData("Password1!", false)]                   // base word "password" is blocklisted
    [InlineData("P@ssw0rd123!", false)]                 // swaps undone and decoration stripped: "password"
    [InlineData("Welcome@123", false)]                  // "welcome"
    [InlineData("Qwerty@2026", false)]                  // "qwerty"
    [InlineData("1qaz!QAZ", false)]                     // exact NCSC entry, case-insensitive
    [InlineData("Mosquito#2026", false)]                // curated context word
    [InlineData("AeroGuard@1", false)]                  // curated context word
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Password_policy(string? password, bool accepted) =>
        Assert.Equal(accepted, PasswordRules.Validate(password) is null);

    [Fact]
    public void Each_failure_names_the_rule()
    {
        Assert.Equal("Password must be at least 8 characters.", PasswordRules.Validate("Vq7!zmb"));
        Assert.Equal("Password must contain an uppercase letter (A–Z).", PasswordRules.Validate("vq7!zmbt"));
        Assert.Equal("Password must contain a lowercase letter (a–z).", PasswordRules.Validate("VQ7!ZMBT"));
        Assert.Equal("Password must contain a number (0–9).", PasswordRules.Validate("Vqx!zmbt"));
        Assert.StartsWith("Password must contain a special character", PasswordRules.Validate("Vq7xzmbt"));
        Assert.StartsWith("Password is too common", PasswordRules.Validate("Password1!"));
    }

    [Fact]
    public void Length_upper_bound_is_128()
    {
        var ok = "Vq7!" + string.Concat(Enumerable.Range(0, 124).Select(i => "zmbtkr"[i % 6]));
        Assert.Equal(128, ok.Length);
        Assert.Null(PasswordRules.Validate(ok));
        Assert.Equal("Password must be at most 128 characters.", PasswordRules.Validate(ok + "x"));
    }

    [Fact]
    public void The_special_set_is_the_32_ascii_punctuation_characters_and_each_one_counts()
    {
        Assert.Equal("!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~", PasswordRules.SpecialCharacters); // same string as frontend PW_SPECIAL
        Assert.Equal(32, PasswordRules.SpecialCharacters.Distinct().Count());
        foreach (var c in PasswordRules.SpecialCharacters)
            Assert.Null(PasswordRules.Validate("Vq7zmbt" + c));
    }

    [Fact]
    public void The_offline_blocklist_is_loaded_from_the_embedded_files()
    {
        Assert.InRange(PasswordRules.BlocklistCount, 97_000, 99_000); // NCSC top 100k (97,746 unique, case-insensitive) + curated
        Assert.True(PasswordRules.IsCommon("123456"));
        Assert.True(PasswordRules.IsCommon("P@SSW0RD"));
        Assert.False(PasswordRules.IsCommon("Vq7!zmbt"));
    }

    [Fact]
    public void Temporary_passwords_are_20_characters_random_and_always_satisfy_the_policy()
    {
        var all = Enumerable.Range(0, 1000).Select(_ => PasswordRules.GenerateTemporary()).ToList();
        Assert.All(all, p =>
        {
            Assert.Equal(20, p.Length);
            Assert.Null(PasswordRules.Validate(p));
            Assert.DoesNotContain(p, c => "0O1lI".Contains(c)); // unambiguous alphabet
        });
        Assert.Equal(all.Count, all.Distinct().Count());
    }

    [Theory]
    [InlineData("name@gmail.com", true)]
    [InlineData("  First.Last+aeroguard@GMAIL.com ", true)] // trimmed, any case
    [InlineData("name@googlemail.com", false)]
    [InlineData("name@aeroguard.test", false)]
    [InlineData("name@gmail.com.evil.net", false)]
    [InlineData(".name@gmail.com", false)]
    [InlineData("na me@gmail.com", false)]
    [InlineData("@gmail.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Gmail_rule(string? email, bool accepted) =>
        Assert.Equal(accepted, GmailRules.Validate(email) is null);
}
