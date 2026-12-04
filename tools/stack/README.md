# AeroGuard local stack launcher (template)

`aeroguard-stack.ps1` checks, starts, reports on and stops the local AeroGuard stack in a fixed order: Photon → FastAPI → backend → UI. It is a **template**. It does not replace the launchers in use on PC 1, and it has not been used against the real stack.

## Use

```powershell
copy config\real.example.json D:\private\real.json      # private, untracked; replace every <...>
.\aeroguard-stack.ps1 -Config D:\private\real.json -Environment REAL -Action Check
.\aeroguard-stack.ps1 -Config D:\private\real.json -Environment REAL -Action Start -DryRun
.\aeroguard-stack.ps1 -Config D:\private\real.json -Environment REAL -Action Start
.\aeroguard-stack.ps1 -Config D:\private\real.json -Environment REAL -Action Status
.\aeroguard-stack.ps1 -Config D:\private\real.json -Environment REAL -Action Stop [-IncludeShared] [-Force]
```

| Environment | Ports (PC 1) | Allowed actions | Notes |
|---|---|---|---|
| REAL | 2322 / 8010 / 5181 / 4201 | all | Catalog must match `^AeroGuard_Real` and may not be a protected catalog. |
| E2E | 5281 (backend); Playwright owns 4501 | Check, Status, Stop | **Start and Serve are blocked (fail closed)** until GO-4/5 (E2E migrations 9–11) and a dedicated E2E JWT key are approved. Only a reviewed change to this script lifts the block. |
| RECOVERY | none started | Check, Status | Verifies a PC 2 restore. It never starts or stops a service. |

## What it refuses (fails safe)

- **Config problems:**
  - unfilled `<...>` placeholders;
  - an environment that differs from `-Environment`;
  - a protected catalog or protected media root;
  - secrets or connection strings in `backend.env`;
  - a `jwtSigningKeyFile` field, which is PROPOSED only.
- **Missing pieces:** a missing file, key or build output, or a key shorter than 24 characters.
- **Identity mismatch:**
  - the FastAPI source SHA or checkpoint SHA differs from the config (`MODEL IDENTITY MISMATCH`);
  - a dirty checkout or a checkout at the wrong commit.
- **Port problems:**
  - a port held by another program (FOREIGN): Start and Stop both refuse, and nothing is stopped;
  - a migration count that differs from `expectedMigrations`, or a catalog it cannot read. The migration count is read only.

## What it never does

- It never builds, restores or migrates.
- It never creates, resets or seeds a catalog.
- **What Stop ends.** Stop ends only listeners that match the config: the same owner SID, executable path and command line. For a venv python, the listener's parent must be the configured venv python.
  - **Limit:** this proves that a process matches the config. It does **not** prove that this launcher started it.
  - **Consequence:** a config that points at the folders of another running stack, such as the protected 4201/5181 runtime, would match that stack.
  - **Rule:** never point a config at a protected runtime's folders.
- **How Stop ends it.** Stop is graceful first; `/F` needs `-Force`.
- **No-build backend:** `run = no-build` always binds 5181 through the `http` launch profile. Any other backend port needs `run = dll`.

Secrets are read from files by the child process only. They never appear in arguments, logs or this config. The JWT signing key stays in backend user-secrets.

## Versions it was written against (PC 1, 4 Dec 2026)

| Component | Version |
|---|---|
| Node / npm | 22.23.2 / 11.6.0 |
| Angular | 22.2.x (CLI 22.2.7) |
| .NET SDK / ASP.NET Core | 10.0.401 / 10.0.12 |
| SQL Server LocalDB | 17.0.4025.3 |
| Python | 3.10.11; torch 2.14.1+cpu (exact pins live with the inference service source, published separately) |
| FFmpeg | 9.0.2 |
| JDK / Photon | 21.0.13.1 / 1.3.0 |
| PMTiles | `sri-lanka-20261124-z15.pmtiles` |

## Tests

```powershell
.\tests\run-template-tests.ps1 -WorkDir <new empty folder> -GitRepoClean <clean git checkout> -GitCommit <its HEAD>
```

- **How it tests.** It uses only:
  - dummy files;
  - a folder whose name contains a double space and `' [ ] & $ ;`;
  - fake listeners on ports 47101–47106;
  - an unreachable SQL address.
- **Optional `-VenvPython`.** Point it at a **non-production** venv `python.exe` to run the venv-identity cases. Without it those cases report SKIP.
- **Not verified:**
  - a Start or Stop against the real services;
  - a fresh PC 2 install;
  - E2E against a migrated catalog (GO-4/5/6).
