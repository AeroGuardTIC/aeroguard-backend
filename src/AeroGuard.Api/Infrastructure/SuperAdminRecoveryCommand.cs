using AeroGuard.DataAccess.Services;

namespace AeroGuard.Api.Infrastructure;

/// <summary>
/// F9 (Decision 7.2) console command:
/// <c>--recover-superadmin &lt;UserID&gt; --approval-ref &lt;ref&gt; --operator &lt;name&gt; --reason &lt;text&gt;</c>.
/// Server console only (no HTTP route). The temporary password is written once to this console and nowhere else.
/// </summary>
public static class SuperAdminRecoveryCommand
{
    public const string Flag = "--recover-superadmin";

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, TextWriter output, TextWriter error)
    {
        string? Arg(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : null;
        }

        using var scope = services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<AccountService>().RecoverSuperAdminOfflineAsync(
            Arg(Flag) ?? "", Arg("--approval-ref"), Arg("--operator"), Arg("--reason"));
        if (!result.Succeeded)
        {
            await error.WriteLineAsync($"recover-superadmin: REFUSED ({result.Error}): {result.Detail}");
            return 2;
        }

        await output.WriteLineAsync($"recover-superadmin: {result.Value!.PublicUid} reset; all sessions revoked; audit event SUPERADMIN_OFFLINE_RECOVERY recorded.");
        await output.WriteLineAsync($"Temporary password (shown once, expires in 72 h, must be changed at first sign-in): {result.Value.TemporaryPassword}");
        return 0;
    }
}
