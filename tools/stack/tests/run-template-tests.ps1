# Fixture tests for aeroguard-stack.ps1. Harmless only: dummy files in a temp folder, fake TCP listeners on ports 47101-47106,
# a deliberately unreachable SQL address. No AeroGuard service, catalog, media root or credential is touched.
# -VenvPython (optional): a NON-production venv python.exe for the venv-identity cases; without it they report SKIP.
[CmdletBinding(PositionalBinding = $false)]
param([Parameter(Mandatory)][string]$WorkDir, [Parameter(Mandatory)][string]$GitRepoClean, [Parameter(Mandatory)][string]$GitCommit, [string]$VenvPython)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$stack = Join-Path $root 'aeroguard-stack.ps1'
if (Test-Path $WorkDir) { throw "ABORT: $WorkDir exists" }
New-Item -ItemType Directory $WorkDir | Out-Null
foreach ($p in 47101..47106) { if (Get-NetTCPConnection -State Listen -LocalPort $p -ErrorAction SilentlyContinue) { throw "ABORT: fixture port $p busy" } }
$ps = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$results = New-Object System.Collections.Generic.List[string]; $fail = 0

# fixtures
$svcDir = New-Item -ItemType Directory "$WorkDir\svc"; '# dummy service source; only its SHA-256 is checked' | Set-Content "$svcDir\app_contract_v1.py"
[IO.File]::WriteAllBytes("$WorkDir\dummy.pt", [Text.Encoding]::ASCII.GetBytes('not a model'))
'k' * 40 | Set-Content "$WorkDir\service.key" -NoNewline
foreach ($f in 'photon.jar', 'ffmpeg.exe', 'api.dll') { 'x' | Set-Content "$WorkDir\$f" }
New-Item -ItemType Directory "$WorkDir\photon-data", "$WorkDir\media" | Out-Null
'$l=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,[int]$args[-1]);$l.Start();while($true){Start-Sleep 1}' | Set-Content "$WorkDir\listener.ps1"
$appSha = (Get-FileHash "$svcDir\app_contract_v1.py").Hash.ToLower(); $ptSha = (Get-FileHash "$WorkDir\dummy.pt").Hash.ToLower()

function New-Cfg($name, [scriptblock]$edit) {
    $c = [ordered]@{ environment = 'REAL'; ports = [ordered]@{ photon = 47102; fastapi = 47103; backend = 47101; ui = 47104 }; sqlServer = 'tcp:127.0.0.1,1'
        catalog = 'AeroGuard_RealFixture'; expectedMigrations = 11; protectedCatalogs = @('AeroGuard_Manual'); mediaRoot = "$WorkDir\media"; protectedMediaRoots = @()
        ffmpeg = "$WorkDir\ffmpeg.exe"; pmtiles = $null; logDir = "$WorkDir\logs"
        photon = [ordered]@{ enabled = $true; java = $ps; jar = "$WorkDir\photon.jar"; dataDir = "$WorkDir\photon-data" }
        fastapi = [ordered]@{ enabled = $false; serviceDir = "$svcDir"; python = $ps; appSha256 = $appSha; checkpoint = "$WorkDir\dummy.pt"; checkpointSha256 = $ptSha
            classMapSha256 = 'b7443b823eed259ac2d9cdebe327fb63bd1601a599b092d99669c079c482887b'; modelName = 'm'; modelVersion = 'v'; keyFile = "$WorkDir\service.key" }
        backend = [ordered]@{ enabled = $false; dir = $GitRepoClean; commit = $GitCommit; run = 'dll'; dll = "$WorkDir\api.dll"; aiMode = 'Mock'; bootstrapCredFile = $null; env = [ordered]@{} }
        frontend = [ordered]@{ enabled = $false } }
    & $edit $c
    $f = "$WorkDir\$name.json"; $c | ConvertTo-Json -Depth 5 | Set-Content $f -Encoding utf8; $f
}
function Invoke-Case($id, $expect, $cfg, $envName, $action, [string[]]$extra = @()) {
    $ErrorActionPreference = 'Continue'  # the child's STOP arrives on stderr; capture it as text
    $out = (& $ps -NoProfile -ExecutionPolicy Bypass -File $stack -Config $cfg -Environment $envName -Action $action @extra 2>&1 | Out-String)
    $ok = $out -match $expect
    if (-not $ok) { $script:fail++ }
    $line = "{0}|{1}|expect=/{2}/|{3}" -f $id, $(if ($ok) { 'PASS' } else { 'FAIL' }), $expect, (($out -replace '\s+', ' ').Trim() -replace '^(.{0,220}).*$', '$1')
    $script:results.Add($line); $line
}
function Start-Fixture($port, [string[]]$extra) { Start-Process $ps -WindowStyle Hidden -PassThru -ArgumentList (@('-NoProfile', '-File', "$WorkDir\listener.ps1") + $extra + @("$port")) }
function Wait-Port($port) { for ($i = 0; $i -lt 20; $i++) { if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { return }; Start-Sleep -Milliseconds 500 }; throw "fixture $port not listening" }

# T00 parser
$errs = $null; [void][Management.Automation.Language.Parser]::ParseFile($stack, [ref]$null, [ref]$errs)
$results.Add("T00-parser|$(if ($errs.Count -eq 0) { 'PASS' } else { $fail++; 'FAIL' })|errors=$($errs.Count)")
# config / identity failures
Invoke-Case 'T01-missing-config' 'config not found' "$WorkDir\nope.json" 'REAL' 'Check'
Invoke-Case 'T02-unknown-environment' "unknown environment 'PROD'" (New-Cfg 't02' { param($c) $c.environment = 'PROD' }) 'REAL' 'Check'
Invoke-Case 'T03-environment-mismatch' "is for 'REAL' but -Environment is 'E2E'" (New-Cfg 't03' { param($c) }) 'E2E' 'Check'
Invoke-Case 'T04-protected-catalog' 'is protected' (New-Cfg 't04' { param($c) $c.catalog = 'AeroGuard_Manual' }) 'REAL' 'Check'
Invoke-Case 'T05-catalog-wrong-env' 'does not belong to environment REAL' (New-Cfg 't05' { param($c) $c.catalog = 'AeroGuard_E2E' }) 'REAL' 'Check'
$t06 = New-Cfg 't06' { param($c) }; (Get-Content $t06 -Raw) -replace 'AeroGuard_RealFixture', '<catalog>' | Set-Content $t06
Invoke-Case 'T06-unfilled-placeholder' 'placeholders' $t06 'REAL' 'Check'
Invoke-Case 'T07-secret-in-env' 'must not carry secrets' (New-Cfg 't07' { param($c) $c.backend.env['AiInference__FastApi__ApiKey'] = 'x' }) 'REAL' 'Check'
Invoke-Case 'T08-jwt-key-proposed-only' 'PROPOSED only' (New-Cfg 't08' { param($c) $c.jwtSigningKeyFile = 'x' }) 'REAL' 'Check'
Invoke-Case 'T09-recovery-start-refused' 'verification only' (New-Cfg 't09' { param($c) $c.environment = 'RECOVERY'; $c.catalog = 'AeroGuard_RealQA_PC2Check_1'; $c.photon.enabled = $false }) 'RECOVERY' 'Start'
# dependency / model / credential failures
Invoke-Case 'T10-missing-dependency' 'photon.jar missing' (New-Cfg 't10' { param($c) $c.photon.jar = "$WorkDir\absent.jar" }) 'REAL' 'Check'
Invoke-Case 'T11-missing-credential' 'fastapi.keyFile missing' (New-Cfg 't11' { param($c) $c.fastapi.enabled = $true; $c.fastapi.keyFile = "$WorkDir\absent.key" }) 'REAL' 'Check'
Invoke-Case 'T12-model-identity-mismatch' 'MODEL IDENTITY MISMATCH' (New-Cfg 't12' { param($c) $c.fastapi.enabled = $true; $c.fastapi.checkpointSha256 = 'd9502908fd0eb73a61286692666dc04293c5802fbe9ed864485938d380ede390' }) 'REAL' 'Check'
Invoke-Case 'T13-service-source-changed' 'differs from the approved app_contract_v1.py' (New-Cfg 't13' { param($c) $c.fastapi.enabled = $true; $c.fastapi.appSha256 = '0' * 64 }) 'REAL' 'Check'
Invoke-Case 'T14-protected-media-root' 'is a protected media root' (New-Cfg 't14' { param($c) $c.backend.enabled = $true; $c.protectedMediaRoots = @("$WorkDir\media") }) 'REAL' 'Check'
Invoke-Case 'T15-catalog-unverifiable' 'cannot be verified' (New-Cfg 't15' { param($c) $c.backend.enabled = $true }) 'REAL' 'Check'
Invoke-Case 'T15a-relative-ffmpeg' 'ffmpeg must be a fully qualified' (New-Cfg 't15a' { param($c) $c.backend.enabled = $true; $c.ffmpeg = '.\ffmpeg.exe' }) 'REAL' 'Check'
Invoke-Case 'T15b-ffmpeg-directory' 'ffmpeg executable file missing' (New-Cfg 't15b' { param($c) $c.backend.enabled = $true; $c.ffmpeg = $WorkDir }) 'REAL' 'Check'
Invoke-Case 'T15c-ffmpeg-path-override' 'configure the FFmpeg executable in ffmpeg' (New-Cfg 't15c' { param($c) $c.backend.env['FrameExtraction__FfmpegPath'] = 'ffmpeg.exe' }) 'REAL' 'Check'
# start order + dry run (no DB: backend disabled)
Invoke-Case 'T16-dryrun-order' '(?s)start photon -> fastapi.*DRY RUN: nothing started' (New-Cfg 't16' { param($c) $c.fastapi.enabled = $true }) 'REAL' 'Start' @('-DryRun')
# ports and process ownership
$foreign = Start-Fixture 47101 @(); $ours = Start-Fixture 47102 @('-jar', "$WorkDir\photon.jar", '-listen-port'); Wait-Port 47101; Wait-Port 47102
try {
    $both = New-Cfg 't17' { param($c) $c.backend.enabled = $true }
    Invoke-Case 'T17-status-ours-foreign' '(?s)photon\s+47102\s+OURS.*backend\s+47101\s+FOREIGN' $both 'REAL' 'Status'
    Invoke-Case 'T18-start-refuses-foreign-port' 'held by an unexpected process' (New-Cfg 't18' { param($c) $c.ports.photon = 47101 }) 'REAL' 'Start' @('-DryRun')
    Invoke-Case 'T19-stop-refuses-when-foreign-present' 'nothing was stopped' $both 'REAL' 'Stop' @('-IncludeShared', '-Force')
    $results.Add("T20-foreign-and-ours-survive-refused-stop|$(if ((Get-Process -Id $foreign.Id -ErrorAction SilentlyContinue) -and (Get-Process -Id $ours.Id -ErrorAction SilentlyContinue)) { 'PASS' } else { $fail++; 'FAIL' })|pids $($foreign.Id),$($ours.Id)")
    $only = New-Cfg 't21' { param($c) }
    Invoke-Case 'T21-stop-shared-needs-flag' 'shared fastapi/photon left running' $only 'REAL' 'Stop'
    Invoke-Case 'T22-stop-verified-ours' 'stopped photon on 47102' $only 'REAL' 'Stop' @('-IncludeShared', '-Force')
    Start-Sleep 1
    $results.Add("T23-ours-stopped-foreign-alive|$(if (-not (Get-Process -Id $ours.Id -ErrorAction SilentlyContinue) -and (Get-Process -Id $foreign.Id -ErrorAction SilentlyContinue)) { 'PASS' } else { $fail++; 'FAIL' })|ours $($ours.Id) gone, foreign $($foreign.Id) alive")
} finally {
    foreach ($p in $foreign, $ours) { if (Get-Process -Id $p.Id -ErrorAction SilentlyContinue) { Stop-Process -Id $p.Id -Force } }
}
# E2E fail-closed gate, no-build port guard
$e2e = New-Cfg 't24' { param($c) $c.environment = 'E2E'; $c.catalog = 'AeroGuard_E2E_Fixture' }
Invoke-Case 'T24-e2e-start-blocked' 'E2E Start/Serve is blocked' $e2e 'E2E' 'Start' @('-DryRun')
Invoke-Case 'T25-e2e-serve-blocked' 'E2E Start/Serve is blocked' $e2e 'E2E' 'Serve' @('-Service', 'backend')
Invoke-Case 'T26-e2e-check-still-allowed' 'CHECK PASS' $e2e 'E2E' 'Check'
Invoke-Case 'T27-nobuild-needs-5181' 'always binds 5181' (New-Cfg 't27' { param($c) $c.backend.enabled = $true; $c.backend.run = 'no-build' }) 'REAL' 'Check'
# paths with a double space and ' [ ] & $ ; (quoting and wildcard safety)
$odd = Join-Path $WorkDir 'odd  dir '' [x] & $y ;'; [void][IO.Directory]::CreateDirectory($odd)
$oddSvc = Join-Path $odd 'svc [1]'; [void][IO.Directory]::CreateDirectory($oddSvc)
[IO.File]::WriteAllText((Join-Path $oddSvc 'app_contract_v1.py'), '# dummy'); [IO.File]::WriteAllText((Join-Path $oddSvc '.env'), 'X=1')
$oddApp = (Get-FileHash -LiteralPath (Join-Path $oddSvc 'app_contract_v1.py')).Hash.ToLower()
Invoke-Case 'T28-env-file-found-in-bracketed-path' 'a \.env exists beside the service' (New-Cfg 't28' { param($c) $c.photon.enabled = $false; $c.fastapi.enabled = $true; $c.fastapi.serviceDir = $oddSvc; $c.fastapi.appSha256 = $oddApp }) 'REAL' 'Check'
$node = (Get-Command node -ErrorAction SilentlyContinue).Source
if (-not $node) { $results.Add('T29-T32-ui-start-stop-odd-path|SKIP|node not found') } else {
    $fe = Join-Path $odd 'fe'; $web = Join-Path $fe 'web'; $ngDir = Join-Path $web 'node_modules\@angular\cli\bin'; [void][IO.Directory]::CreateDirectory($ngDir)
    [IO.File]::WriteAllText((Join-Path $ngDir 'ng.js'), "const p=+process.argv[process.argv.indexOf('--port')+1];require('http').createServer((q,r)=>{r.writeHead(200);r.end('ok')}).listen(p,'127.0.0.1');")
    $g = @('-c', 'user.name=fixture', '-c', 'user.email=fixture@invalid'); git -C $fe init -q; git -C $fe @g add -A; git -C $fe @g commit -q -m fixture
    $uiTmp = New-Cfg 't29' { param($c) $c.photon.enabled = $false; $c.logDir = (Join-Path $odd 'logs'); $c.frontend = [ordered]@{ enabled = $true; webDir = $web; commit = (git -C $fe rev-parse --short=7 HEAD); ngConfiguration = 'fixture' } }
    $uiCfg = Join-Path $odd 'ui cfg.json'; [IO.File]::Copy($uiTmp, $uiCfg)
    try {
        Invoke-Case 'T29-ui-start-odd-path' '(?s)ui started on 47104 and healthy.*START PASS' $uiCfg 'REAL' 'Start'
        Invoke-Case 'T30-ui-status-ours' 'ui\s+47104\s+OURS' $uiCfg 'REAL' 'Status'
        Invoke-Case 'T31-ui-stop-verified' 'stopped ui on 47104' $uiCfg 'REAL' 'Stop' @('-Force')
        Start-Sleep 1
        $results.Add("T32-ui-listener-gone|$(if (-not (Get-NetTCPConnection -State Listen -LocalPort 47104 -ErrorAction SilentlyContinue)) { 'PASS' } else { $fail++; 'FAIL' })|47104")
    } finally { foreach ($id in @(Get-NetTCPConnection -State Listen -LocalPort 47104 -ErrorAction SilentlyContinue).OwningProcess) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue } }
}
# venv python identity: the listener is the base interpreter; OURS only when its parent is the configured venv python
if (-not $VenvPython) { $results.Add('T33-T34-venv-identity|SKIP|no -VenvPython given') } else {
    $pyHome = (Get-Content -LiteralPath (Join-Path (Split-Path (Split-Path $VenvPython)) 'pyvenv.cfg') | Where-Object { $_ -match '^home\s*=\s*(.+)$' } | ForEach-Object { $Matches[1].Trim() })
    $code = "import socket,sys,time; s=socket.socket(); s.bind(('127.0.0.1',int(sys.argv[-1]))); s.listen(); time.sleep(120)"
    $venv = Start-Process $VenvPython -PassThru -WindowStyle Hidden -ArgumentList "-c `"$code`" uvicorn app_contract_v1:app --port 47105"
    $base = Start-Process (Join-Path $pyHome 'python.exe') -PassThru -WindowStyle Hidden -ArgumentList "-c `"$code`" uvicorn app_contract_v1:app --port 47106"
    try {
        Wait-Port 47105; Wait-Port 47106
        Invoke-Case 'T33-venv-child-is-ours' 'fastapi\s+47105\s+OURS' (New-Cfg 't33' { param($c) $c.photon.enabled = $false; $c.fastapi.enabled = $true; $c.fastapi.python = $VenvPython; $c.ports.fastapi = 47105 }) 'REAL' 'Status'
        Invoke-Case 'T34-base-python-direct-is-foreign' 'fastapi\s+47106\s+FOREIGN' (New-Cfg 't34' { param($c) $c.photon.enabled = $false; $c.fastapi.enabled = $true; $c.fastapi.python = $VenvPython; $c.ports.fastapi = 47106 }) 'REAL' 'Status'
    } finally { foreach ($p in $venv, $base) { cmd /c "taskkill /PID $($p.Id) /T /F >nul 2>&1" } }
}
$results.Add("SUMMARY|cases=$($results.Count)|failed=$fail|$(if ($fail -eq 0) { 'PASS' } else { 'FAIL' })")
$results | Set-Content "$WorkDir\results.txt" -Encoding utf8
$results[-1]
