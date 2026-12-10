# AeroGuard stack launcher (template). Windows PowerShell 5.1, ASCII only, no secrets in this file or on any command line.
# Generalises the proven PC 1 scripts (real-stack.ps1, real-qa-stack.ps1, real-exp05.ps1, start-photon.ps1, start-e2e-backend.ps1).
#   Check  : read-only. Config, environment identity, dependencies, source commits, model identity, credential files, ports, catalog.
#   Status : read-only. Each port: DOWN / OURS (verified identity) / FOREIGN.
#   Start  : Check, then starts only services that are DOWN, in order photon -> fastapi -> backend -> ui, with a health check after each.
#            A port held by anything that is not verifiably ours stops the run. -DryRun prints the plan and starts nothing.
#   Stop   : stops only listeners whose owner SID, executable and command line match this config (ui, backend; -IncludeShared adds
#            fastapi + photon). Graceful first; -Force escalates ONLY for already-verified PIDs. Never touches anything else.
# Never: applies migrations, creates/resets/reseeds a catalog, builds source, rotates keys, prints a secret.
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory)][string]$Config,
    [Parameter(Mandatory)][ValidateSet('REAL', 'E2E', 'RECOVERY')][string]$Environment,
    [Parameter(Mandatory)][ValidateSet('Check', 'Status', 'Start', 'Stop', 'Serve')][string]$Action,
    [ValidateSet('photon', 'fastapi', 'backend', 'ui')][string]$Service,
    [switch]$DryRun, [switch]$IncludeShared, [switch]$Force
)
$ErrorActionPreference = 'Stop'
$self = $MyInvocation.MyCommand.Path
function Stop-Run($msg) { throw "STOP: $msg" }
function Assert-That($ok, $msg) { if (-not $ok) { Stop-Run $msg } }
function Get-Sha($f) { (Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash.ToLowerInvariant() }

# ---------- 1. config + environment identity ----------
Assert-That (Test-Path -LiteralPath $Config) "config not found: $Config"
$Config = (Resolve-Path -LiteralPath $Config).ProviderPath  # the Serve child must get an absolute path
$raw = Get-Content -LiteralPath $Config -Raw
Assert-That ($raw -notmatch '<[A-Za-z][^>]*>') 'config still contains <placeholders>; copy the example and fill every value'
$c = $raw | ConvertFrom-Json
function Expand($v) { if ($v -is [string]) { [Environment]::ExpandEnvironmentVariables($v) } else { $v } }
foreach ($o in @($c, $c.ports, $c.backend, $c.frontend, $c.fastapi, $c.photon)) { if ($o) { foreach ($p in $o.PSObject.Properties) { $p.Value = Expand $p.Value } } }
Assert-That ($c.environment -in 'REAL', 'E2E', 'RECOVERY') "unknown environment '$($c.environment)' in config"
Assert-That ($c.environment -eq $Environment) "config is for '$($c.environment)' but -Environment is '$Environment'; refusing to guess"
Assert-That (-not $c.PSObject.Properties['jwtSigningKeyFile']) 'dedicated E2E JWT key is PROPOSED only (Stage 0 checklist section H); not implemented in this launcher'
if ($Environment -eq 'RECOVERY') { Assert-That ($Action -in 'Check', 'Status') 'RECOVERY (PC 2) is verification only: services are never started or stopped there' }
# Fail closed: lifted only by a reviewed change after the TL approves GO-4/5 (E2E migrations 9-11) and a dedicated E2E JWT key.
if ($Environment -eq 'E2E') { Assert-That ($Action -in 'Check', 'Status', 'Stop') 'E2E Start/Serve is blocked until GO-4/5 (AeroGuard_E2E migrations 9-11) and dedicated E2E JWT isolation are approved' }
$protected = @($c.protectedCatalogs) + @('AeroGuard', 'AeroGuard_Manual')
Assert-That ($c.catalog -and $c.catalog -notin $protected) "catalog '$($c.catalog)' is protected or empty"
$pattern = @{ REAL = '^AeroGuard_Real[A-Za-z0-9_]+$'; E2E = '^AeroGuard_E2E[A-Za-z0-9_]*$'; RECOVERY = '_PC2Check_' }[$Environment]
Assert-That ($c.catalog -match $pattern) "catalog '$($c.catalog)' does not belong to environment $Environment ($pattern)"
foreach ($k in @($c.backend.env.PSObject.Properties.Name)) { Assert-That ($k -notmatch '(?i)password|apikey|signingkey|secret|token|connectionstrings') "backend.env must not carry secrets or connection strings ($k); use the *File settings" }
Assert-That (@($c.backend.env.PSObject.Properties.Name) -notcontains 'FrameExtraction__FfmpegPath') 'configure the FFmpeg executable in ffmpeg, not backend.env'
$ports = [ordered]@{}; foreach ($s in 'photon', 'fastapi', 'backend', 'ui') { $k = if ($s -eq 'ui') { 'frontend' } else { $s }; if ($c.$k -and $c.$k.enabled) { $ports[$s] = [int]$c.ports.$s } }
foreach ($s in $ports.Keys) { Assert-That ($ports[$s] -gt 1024 -and $ports[$s] -lt 65536) "invalid port for $s" }
if ($ports.Contains('backend') -and $c.backend.run -ne 'dll') { Assert-That ($ports.backend -eq 5181) 'backend run=no-build uses launch profile http, which always binds 5181; use run=dll for any other port' }
$mySid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value

# ---------- 2. process identity ----------
function Get-Listeners($port) { @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique) }
function Get-ProcInfo($id) {
    $p = Get-CimInstance Win32_Process -Filter "ProcessId=$id" -ErrorAction SilentlyContinue
    if (-not $p) { return $null }
    $o = Invoke-CimMethod -InputObject $p -MethodName GetOwnerSid -ErrorAction SilentlyContinue
    [pscustomobject]@{ Id = [int]$p.ProcessId; ParentId = [int]$p.ParentProcessId; Path = [string]$p.ExecutablePath; Command = [string]$p.CommandLine
        Created = [string]$p.CreationDate; CreatedAt = $p.CreationDate; Sid = [string]$o.Sid }
}
# A Windows venv python.exe is a launcher: the listener is the base interpreter, started by the configured venv python.
function Test-VenvChild($p) {
    $parent = Get-ProcInfo $p.ParentId
    $parent -and $parent.Sid -eq $mySid -and (Test-Same $parent.Path $c.fastapi.python) -and $parent.CreatedAt -le $p.CreatedAt -and
    $parent.Command -match 'uvicorn\s+app_contract_v1:app' -and $parent.Command -match "--port\s+$($ports.fastapi)\b"
}
function Test-Same($a, $b) { $a -and $b -and [string]::Equals([IO.Path]::GetFullPath($a), [IO.Path]::GetFullPath($b), [StringComparison]::OrdinalIgnoreCase) }
function Test-Ours($svc, $p) {
    if (-not $p -or $p.Sid -ne $mySid -or -not $p.Command) { return $false }
    $port = $ports[$svc]; $cmd = $p.Command
    switch ($svc) {
        'photon' { (Test-Same $p.Path $c.photon.java) -and $cmd.Contains($c.photon.jar) -and $cmd -match "-listen-port\s+$port\b" }
        'fastapi' { $cmd -match 'uvicorn\s+app_contract_v1:app' -and $cmd -match "--port\s+$port\b" -and ((Test-Same $p.Path $c.fastapi.python) -or (Test-VenvChild $p)) }
        'backend' { if ($c.backend.run -eq 'dll') { $cmd.Contains($c.backend.dll) } else { Test-Same $p.Path (Join-Path $c.backend.dir 'src\AeroGuard.Api\bin\Debug\net10.0\AeroGuard.Api.exe') } }
        'ui' { [IO.Path]::GetFileName($p.Path) -ieq 'node.exe' -and $cmd.Contains($c.frontend.webDir) -and $cmd -match "--port\s+$port\b" }
    }
}
function Get-PortState($svc) {
    $ids = Get-Listeners $ports[$svc]
    if ($ids.Count -eq 0) { return [pscustomobject]@{ State = 'DOWN'; Proc = $null } }
    if ($ids.Count -gt 1) { return [pscustomobject]@{ State = 'FOREIGN'; Proc = $null } }
    $p = Get-ProcInfo $ids[0]
    [pscustomobject]@{ State = $(if (Test-Ours $svc $p) { 'OURS' } else { 'FOREIGN' }); Proc = $p }
}

# ---------- 3. checks (read-only) ----------
function Test-Clean($dir, $commit) { (git -C $dir rev-parse --short=7 HEAD) -eq $commit -and @(git -C $dir status --porcelain=v1 --untracked-files=no).Count -eq 0 }
function Invoke-Checks {
    $r = [ordered]@{}
    if ($c.fastapi.enabled) {
        foreach ($f in 'python', 'checkpoint', 'keyFile') { Assert-That (Test-Path -LiteralPath $c.fastapi.$f) "fastapi.$f missing: $($c.fastapi.$f)" }
        Assert-That (Test-Path -LiteralPath (Join-Path $c.fastapi.serviceDir 'app_contract_v1.py')) 'fastapi service source missing'
        Assert-That ((Get-Sha (Join-Path $c.fastapi.serviceDir 'app_contract_v1.py')) -eq $c.fastapi.appSha256) 'fastapi service source differs from the approved app_contract_v1.py'
        Assert-That ((Get-Sha $c.fastapi.checkpoint) -eq $c.fastapi.checkpointSha256) 'MODEL IDENTITY MISMATCH: checkpoint SHA-256 differs from the approved Exp05 checkpoint'
        Assert-That (-not (Test-Path -LiteralPath (Join-Path $c.fastapi.serviceDir '.env')))'a .env exists beside the service; the key must come from fastapi.keyFile only'
        Assert-That ((Get-Item -LiteralPath $c.fastapi.keyFile).Length -ge 24) 'service key file is shorter than 24 bytes'
        $r.fastapi = 'source + checkpoint identity OK, key file present (value never read here)'
    }
    if ($c.photon.enabled) { foreach ($f in 'java', 'jar', 'dataDir') { Assert-That (Test-Path -LiteralPath $c.photon.$f) "photon.$f missing: $($c.photon.$f)" }; $r.photon = 'java, jar, data present' }
    if ($c.backend.enabled) {
        Assert-That ($c.ffmpeg -match '^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+[\\/])') 'ffmpeg must be a fully qualified Windows path'
        Assert-That (Test-Path -LiteralPath $c.ffmpeg -PathType Leaf) "ffmpeg executable file missing: $($c.ffmpeg)"
        if ($c.pmtiles) { Assert-That (Test-Path -LiteralPath $c.pmtiles) "pmtiles missing: $($c.pmtiles)" }
        Assert-That (Test-Path -LiteralPath $c.mediaRoot -PathType Container) "media root missing: $($c.mediaRoot)"
        foreach ($m in @($c.protectedMediaRoots)) { Assert-That (-not (Test-Same $c.mediaRoot $m)) "media root $($c.mediaRoot) is a protected media root" }
        Assert-That (Test-Clean $c.backend.dir $c.backend.commit) "backend $($c.backend.dir) is not clean at $($c.backend.commit)"
        $bin = if ($c.backend.run -eq 'dll') { $c.backend.dll } else { Join-Path $c.backend.dir 'src\AeroGuard.Api\bin\Debug\net10.0\AeroGuard.Api.dll' }
        Assert-That (Test-Path -LiteralPath $bin) "backend build output missing ($bin); this launcher never builds"
        if ($c.backend.bootstrapCredFile) { Assert-That (Test-Path -LiteralPath $c.backend.bootstrapCredFile) 'bootstrapCredFile configured but missing' }
        $r.backend = "clean at $($c.backend.commit), build present, media root OK"
    }
    if ($c.frontend.enabled) {
        Assert-That (Test-Path -LiteralPath (Join-Path $c.frontend.webDir 'node_modules\@angular\cli\bin\ng.js')) 'frontend node_modules missing (run npm ci in the web folder first)'
        Assert-That (Test-Clean (Split-Path $c.frontend.webDir) $c.frontend.commit) "frontend is not clean at $($c.frontend.commit)"
        $r.ui = "clean at $($c.frontend.commit)"
    }
    foreach ($s in $ports.Keys) { $st = Get-PortState $s; Assert-That ($st.State -ne 'FOREIGN') "port $($ports[$s]) ($s) is held by an unexpected process; resolve it manually, nothing was stopped"; $r["port-$s"] = $st.State }
    if ($c.backend.enabled) {
        # Read-only catalog identity: it must exist with exactly the expected migrations. Never created or migrated here.
        try {
            $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$($c.sqlServer);Database=$($c.catalog);Trusted_Connection=True;Connect Timeout=5;Application Name=aeroguard-stack-check"
            $cn.Open(); try { $q = $cn.CreateCommand(); $q.CommandText = 'SELECT COUNT(*) FROM __EFMigrationsHistory'; $n = [int]$q.ExecuteScalar() } finally { $cn.Close() }
        } catch { Stop-Run "catalog $($c.catalog) on $($c.sqlServer) cannot be verified (missing or unreachable); it is never created by this launcher" }
        Assert-That ($n -eq [int]$c.expectedMigrations) "catalog $($c.catalog) has $n migrations, expected $($c.expectedMigrations); migrations are never applied here"
        $r.catalog = "$($c.catalog): $n migrations"
    }
    $r
}

# ---------- 4. serve (child process; secrets read from files here, only into this process environment) ----------
function Invoke-Serve($svc) {
    switch ($svc) {
        'photon' { & $c.photon.java -Xmx1g -jar $c.photon.jar serve -data-dir $c.photon.dataDir -listen-ip 127.0.0.1 -listen-port $ports.photon -query-timeout 3 }
        'fastapi' {
            $env:AEROGUARD_API_KEY = (Get-Content -LiteralPath $c.fastapi.keyFile -Raw).Trim()
            $env:AEROGUARD_MODEL_PATH = $c.fastapi.checkpoint; $env:AEROGUARD_EXPECTED_SHA256 = $c.fastapi.checkpointSha256
            $env:AEROGUARD_MODEL_NAME = $c.fastapi.modelName; $env:AEROGUARD_MODEL_VERSION = $c.fastapi.modelVersion
            $env:YOLO_AUTOINSTALL = 'false'; $env:PYTHONDONTWRITEBYTECODE = '1'
            Set-Location -LiteralPath $c.fastapi.serviceDir
            & $c.fastapi.python -B -m uvicorn app_contract_v1:app --host 127.0.0.1 --port $ports.fastapi --workers 1
        }
        'backend' {
            $env:ConnectionStrings__AeroGuard = "Server=$($c.sqlServer);Database=$($c.catalog);Trusted_Connection=True;Encrypt=False"
            $env:Database__AllowedDatabases__0 = $c.catalog
            $env:MediaStorage__RootPath = $c.mediaRoot
            $env:FrameExtraction__FfmpegPath = $c.ffmpeg
            $env:AiInference__Mode = $c.backend.aiMode
            if ($c.backend.aiMode -eq 'FastApi') {
                $env:AiInference__FastApi__BaseUrl = "http://127.0.0.1:$($ports.fastapi)"
                $env:AiInference__FastApi__ApiKey = (Get-Content -LiteralPath $c.fastapi.keyFile -Raw).Trim()
                $env:AiInference__FastApi__ExpectedCheckpointSha256 = $c.fastapi.checkpointSha256
            }
            if ($c.photon.enabled) { $env:Geocoding__PhotonBaseUrl = "http://127.0.0.1:$($ports.photon)" }
            if ($c.pmtiles) { $env:MapTiles__PmtilesPath = $c.pmtiles }
            if ($c.backend.bootstrapCredFile) { $b = Get-Content -LiteralPath $c.backend.bootstrapCredFile; $env:Bootstrap__SuperAdminEmail = $b[0]; $env:Bootstrap__SuperAdminPassword = $b[1] }
            foreach ($p in @($c.backend.env.PSObject.Properties)) { Set-Item -Path "Env:$($p.Name)" -Value ([string]$p.Value) }
            $env:ASPNETCORE_URLS = "http://localhost:$($ports.backend)"
            # JWT signing key: user-secrets (Jwt:SigningKey) of the backend project; never in config or Git.
            if ($c.backend.run -eq 'dll') { Set-Location -LiteralPath (Split-Path $c.backend.dll); & dotnet $c.backend.dll }
            else { Set-Location -LiteralPath $c.backend.dir; & dotnet run --no-build --project src\AeroGuard.Api --launch-profile http }
        }
        'ui' { Set-Location -LiteralPath $c.frontend.webDir; & node (Join-Path $c.frontend.webDir 'node_modules\@angular\cli\bin\ng.js') serve --configuration $c.frontend.ngConfiguration --port $ports.ui }
    }
}
function Wait-Healthy($svc, $sec) {
    for ($i = 0; $i -lt $sec; $i += 2) {
        $ok = try {
            switch ($svc) {
                'photon' { (Get-PortState 'photon').State -eq 'OURS' }
                'fastapi' { (Invoke-RestMethod "http://127.0.0.1:$($ports.fastapi)/health" -TimeoutSec 3).status -eq 'ready' }
                'backend' { (Invoke-WebRequest "http://localhost:$($ports.backend)/health" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200 }
                'ui' { (Invoke-WebRequest "http://localhost:$($ports.ui)/login" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200 }
            }
        } catch { $false }
        if ($ok) { return } ; Start-Sleep -Seconds 2
    }
    Stop-Run "$svc not healthy after $sec s (see $($c.logDir)\$svc.log); later services were not started"
}
function Test-ModelIdentity {
    $k = (Get-Content -LiteralPath $c.fastapi.keyFile -Raw).Trim()
    try { $m = Invoke-RestMethod "http://127.0.0.1:$($ports.fastapi)/v1/model" -Headers @{ Authorization = "Bearer $k" } -TimeoutSec 10 } finally { $k = $null }
    Assert-That ($m.checkpointSha256 -eq $c.fastapi.checkpointSha256 -and $m.classMapSha256 -eq $c.fastapi.classMapSha256) 'MODEL IDENTITY MISMATCH reported by the running service'
}

# ---------- 5. actions ----------
switch ($Action) {
    'Serve' { Assert-That $Service '-Service required'; Invoke-Serve $Service }
    'Status' { foreach ($s in $ports.Keys) { $st = Get-PortState $s; '{0,-8} {1,-6} {2}' -f $s, $ports[$s], $st.State } }
    'Check' { (Invoke-Checks).GetEnumerator() | ForEach-Object { '{0,-14} {1}' -f $_.Key, $_.Value }; 'CHECK PASS' }
    'Start' {
        $null = Invoke-Checks
        $plan = @($ports.Keys | Where-Object { (Get-PortState $_).State -eq 'DOWN' })
        "plan ($Environment): start $(if ($plan) { $plan -join ' -> ' } else { 'nothing (all ours and running)' })"
        if ($DryRun) { 'DRY RUN: nothing started'; return }
        New-Item -ItemType Directory -Force $c.logDir | Out-Null
        foreach ($s in $plan) {
            Assert-That ((Get-PortState $s).State -eq 'DOWN') "port $($ports[$s]) ($s) changed state; stopping"
            $log = Join-Path $c.logDir "$s.log"
            # Single-quoted literals ('' escapes ') sent as -EncodedCommand: Start-Process does not quote arguments in PowerShell 5.1.
            $lit = { param($v) "'" + ($v -replace "'", "''") + "'" }
            # Out-File -LiteralPath: the *> redirect treats [ ] in the log path as wildcards in PowerShell 5.1.
            $serve = "& $(& $lit $self) -Config $(& $lit $Config) -Environment $Environment -Action Serve -Service $s *>&1 | Out-File -LiteralPath $(& $lit $log) -Encoding utf8"
            Start-Process powershell -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand',
                [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($serve))) | Out-Null
            Wait-Healthy $s $(if ($s -eq 'ui') { 240 } else { 180 })
            if ($s -eq 'fastapi') { Test-ModelIdentity }
            "$s started on $($ports[$s]) and healthy"
        }
        if ($ports.Contains('fastapi') -and $plan -notcontains 'fastapi') { Test-ModelIdentity }
        foreach ($s in $ports.Keys) { Assert-That ((Get-PortState $s).State -eq 'OURS') "$s is not verifiably ours after start" }
        'START PASS'
    }
    'Stop' {
        $order = @('ui', 'backend') + $(if ($IncludeShared) { @('fastapi', 'photon') } else { @() })
        $targets = @(foreach ($s in $order) { if ($ports.Contains($s)) { $st = Get-PortState $s
                    if ($st.State -eq 'FOREIGN') { Stop-Run "port $($ports[$s]) ($s) is held by an unexpected process; nothing was stopped" }
                    if ($st.State -eq 'OURS') { [pscustomobject]@{ Svc = $s; Proc = $st.Proc } } } })
        foreach ($t in $targets) {
            $again = Get-ProcInfo $t.Proc.Id
            Assert-That ($again -and $again.Created -eq $t.Proc.Created -and (Test-Ours $t.Svc $again)) "$($t.Svc) process changed before stop; no further process stopped"
            # via cmd: in PowerShell 5.1 a taskkill stderr line under ErrorActionPreference=Stop aborts before the -Force path
            cmd /c "taskkill /PID $($again.Id) /T >nul 2>&1"
            if ($LASTEXITCODE -ne 0) {
                if (-not $Force) { Stop-Run "graceful stop of $($t.Svc) (PID $($again.Id)) failed; re-run with -Force to end this verified process" }
                cmd /c "taskkill /PID $($again.Id) /T /F >nul 2>&1"
                Start-Sleep -Milliseconds 500
                Assert-That (-not (Get-Process -Id $again.Id -ErrorAction SilentlyContinue)) "forced stop of $($t.Svc) (PID $($again.Id)) failed"
            }
            "stopped $($t.Svc) on $($ports[$t.Svc]) (PID $($again.Id))"
        }
        if (-not $IncludeShared) { 'shared fastapi/photon left running (use -IncludeShared)' }
        'Sources, catalogs, media, keys and the checkpoint are untouched.'
    }
}
