using AeroGuard.Business.Security;

namespace AeroGuard.Api.Tests;

// Pure rule checks (no host, no database): D56 password policy and the Gmail rule of the password-change popup.
public class PasswordAndGmailRulesTests
{
    [Theory]
    [InlineData("abcdefghijklmn", false)]          // 14 characters: too short
    [InlineData("abcdefghijklmnp", true)]          // 15: minimum
    [InlineData("correct horse battery", true)]    // spaces are allowed (passphrases)
    [InlineData("aaaaaaaaaaaaaab", false)]         // 2 different characters: too repetitive
    [InlineData("abcabcabcabcabc", false)]         // 3 different characters
    [InlineData("abcdabcdabcdabcd", true)]         // 4 different characters
    [InlineData("passwordpassword", false)]        // blocklisted
    [InlineData("PASSWORDPASSWORD", false)]        // blocklist ignores case
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Password_policy(string? password, bool accepted) =>
        Assert.Equal(accepted, PasswordRules.Validate(password) is null);

    [Fact]
    public void Password_length_upper_bound_is_128()
    {
        Assert.Null(PasswordRules.Validate(Repeat(128)));
        Assert.NotNull(PasswordRules.Validate(Repeat(129)));
        static string Repeat(int n) => string.Concat(Enumerable.Range(0, n).Select(i => "abcd"[i % 4]));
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
