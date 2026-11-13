# Backend implementation notes (BE-1: SQL Server, identity, authentication)

## Local development setup

Secrets never go in Git. Set them with user-secrets in `src/AeroGuard.Api`:

```
dotnet user-secrets set "ConnectionStrings:AeroGuard" "Server=(localdb)\MSSQLLocalDB;Database=AeroGuard;Trusted_Connection=True;Encrypt=False"
dotnet user-secrets set "Jwt:SigningKey" "<random, at least 32 bytes>"
dotnet user-secrets set "Bootstrap:SuperAdminEmail" "<synthetic e-mail>"
dotnet user-secrets set "Bootstrap:SuperAdminPassword" "<15+ characters>"
```

Database (development catalog `AeroGuard` only; the startup guard rejects any other server or database):

```
dotnet ef database update --project src/AeroGuard.DataAccess --startup-project src/AeroGuard.Api
dotnet run --project src/AeroGuard.Api -- --seed      # roles, MOH-DEV-01 unit, first SUPER_ADMIN
dotnet test                                            # integration tests use the same local database
```

Migrations are never applied at startup. Review the generated script (`dotnet ef migrations script`) before `database update`.

## Decisions implemented

| Area | Implementation |
|---|---|
| Role keys | `SUPER_ADMIN`, `SPH`, `PHI` (B1 v1.2 D-01; S05 keeps technical `SPH`, UI shows "SPHI – Supervising Public Health Inspector") |
| Permanent identity | Internal GUID key + `PublicUid` `AG-000001` from one SQL Server `SEQUENCE` shared by all roles; unique index; EF throws on change; DB trigger rejects any update |
| Promotion | PHI → SPH keeps GUID and PublicUid; role swap + `RoleChangeRecords` row + security-stamp change + session revocation in one transaction; concurrent promotion → one winner, other 409 |
| Login | `POST /api/v1/auth/login {identifier,password}`; PHI by PublicUid, SUPER_ADMIN/SPH by PublicUid or confirmed e-mail; every failure (unknown, wrong password, locked, disabled, onboarding pending) is the same `401 LOGIN_INVALID` |
| Passwords | ASP.NET Core Identity hasher; D56 minimum 15 / maximum 128, blocklist; D55 lockout 5 failures / 15 min; auth rate limit (429 `RATE_LIMITED`) |
| Onboarding | Admin-created accounts get a one-time temporary password, returned once with `Cache-Control: no-store`, expires in 72 h; `POST /auth/first-login` exchanges it |
| Tokens | Access JWT 15 min, HS256, claims `sub`/`sid`/`role`/`jti`, kept in client memory; every request re-checks session, account status and security stamp |
| Refresh | `__Secure-ag_rt` HttpOnly, Secure, SameSite=Strict, `Path=/api/v1/auth`; per-token SHA-256 ledger; rotation consumes exactly once; reuse revokes the session (strict, no grace) |
| CSRF | Double-submit: `__Secure-ag_csrf` cookie echoed in `X-CSRF-Token` for refresh and logout |
| Sessions | D48 one active session per user (filtered unique index); a new login revokes the old one (REVOKE_OLD) |
| Errors | RFC 7807 ProblemDetails with `code`; unauthenticated → 401 via the challenge handler, never 500; deny-by-default fallback policy |
| Audit | `AccountSecurityEvents` and `RoleChangeRecords` are append-only (DB triggers); no passwords, tokens or raw failed identifiers stored |

## Known gaps / items for review

- **Layering:** use-case services that depend on Identity/EF (`AuthService`, `AccountService`) live in DataAccess and implement Business interfaces. Business holds contracts and pure rules only.
- **E-mail verification:** no mail delivery channel is configured, so SPH accounts sign in by PublicUid until verified Gmail delivery (S05 D19) is approved and implemented.
- **REVOKE_OLD** was chosen for D48 (Abi had not selected REVOKE_OLD vs BLOCK_NEW).
- **Error envelope:** ProblemDetails uses `traceId` (S11 `correlationId` vs `traceId` still open).
- **Database principals:** LocalDB runs as the developer's Windows account. Least-privilege runtime/migration logins and grant-based audit protection apply to a full SQL Server deployment.
- **Password blocklist** is a small embedded list; replace it with a maintained breached-password list before production.
- Account creation has no idempotency key yet.
