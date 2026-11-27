# start_motion_local.ps1 — bring up the whole ARDY motion chain from this PC.
#
#   powershell -ExecutionPolicy Bypass -File start_motion_local.ps1
#   powershell -ExecutionPolicy Bypass -File start_motion_local.ps1 -Persona NO   (switch only)
#
# What it does: opens the ssh -R tunnel (box:6009 -> pc:6009), starts the
# ardy_stream service on the box (loads encoder ~3min first time), starts the
# local TCP->UDP relay into Unity (:6008), then prints READY.
# Requires: ssh (git bash), python, and the SSH password (prompted, memory only).
param(
  [string]$SshHost = "your-gpu-box-host.example.com",
  [int]   $SshPort = 22,
  [string]$User    = "root",
  [string]$Persona = "",          # if set, only switch persona and exit
  [switch]$SkipService            # skip remote start (already running)
)
$ErrorActionPreference = "Stop"
$tools = Split-Path -Parent $MyInvocation.MyCommand.Path
$target = "$User@$SshHost"

# ---- credentials: prompt once, keep in env only (never written to disk) ----
if (-not $env:SSH_PASS) {
  $sec = Read-Host "AutoDL SSH password" -AsSecureString
  $env:SSH_PASS = [Runtime.InteropServices.Marshal]::PtrToStringAuto(
                    [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
}
$env:SSH_ASKPASS = "$tools/askpass.sh" -replace '\\','/'
$env:SSH_ASKPASS_REQUIRE = "force"
$env:DISPLAY = ":0"

function Ssh([string]$cmd) {
  & ssh -p $SshPort -o StrictHostKeyChecking=no $target $cmd
  if ($LASTEXITCODE -ne 0) { throw "ssh failed: $cmd" }
}

# ---- persona-only fast path ----
if ($Persona) {
  Ssh "bash /root/autodl-tmp/persona.sh $Persona"
  exit 0
}

# ---- 1) ssh tunnels: -R 6009/6012 motion streams back to PC, -L 6011/6014 persona control, -L 16006 TTS ----
$tunnel = Get-NetTCPConnection -LocalPort 6009 -State Listen -ErrorAction SilentlyContinue
if (-not $tunnel) {
  Write-Host "[1/3] opening ssh tunnel (6009/6012 motion, 6011/6014 persona control, 16006 tts)..."
  & ssh -f -N -R 6009:127.0.0.1:6009 -R 6012:127.0.0.1:6012 `
        -L 6011:127.0.0.1:6011 -L 6014:127.0.0.1:6014 -L 16006:127.0.0.1:6006 `
        -p $SshPort -o StrictHostKeyChecking=no -o ExitOnForwardFailure=yes $target
  if ($LASTEXITCODE -ne 0) { throw "tunnel failed" }
} else { Write-Host "[1/3] tunnel already up" }

# ---- 2) remote stream service (waits until frames flow, ~3-4 min cold start) ----
if (-not $SkipService) {
  Write-Host "[2/3] starting ARDY stream on box (encoder load ~3min)..."
  Ssh "bash /root/autodl-tmp/start_motion.sh idle"
} else { Write-Host "[2/3] skipped" }

# ---- 3) local TCP->UDP relays: A 6009->6008, B 6012->6009 ----
$relayProcs = Get-CimInstance Win32_Process -Filter "Name='python.exe'" -ErrorAction SilentlyContinue |
              Where-Object { $_.CommandLine -match 'tcp_to_udp_relay' }
if (-not ($relayProcs | Where-Object { $_.CommandLine -match '6009' -and $_.CommandLine -notmatch '6012' })) {
  Write-Host "[3/3] starting TCP->UDP relay A: 6009 -> :6008 ..."
  Start-Process -FilePath python -ArgumentList "tcp_to_udp_relay.py" `
    -WorkingDirectory $tools -RedirectStandardOutput "$tools/relay.log" `
    -RedirectStandardError "$tools/relay.err.log" -WindowStyle Hidden
} else { Write-Host "[3/3] relay A already running" }
if (-not ($relayProcs | Where-Object { $_.CommandLine -match '6012' })) {
  Write-Host "[3/3] starting TCP->UDP relay B: 6012 -> :6009 ..."
  Start-Process -FilePath python -ArgumentList "tcp_to_udp_relay.py --listen 127.0.0.1:6012 --udp 127.0.0.1:6009" `
    -WorkingDirectory $tools -RedirectStandardOutput "$tools/relay_b.log" `
    -RedirectStandardError "$tools/relay_b.err.log" -WindowStyle Hidden
  Start-Sleep 2
} else { Write-Host "[3/3] relay B already running" }

Write-Host ""
Write-Host "READY. In Unity: open Installation scene -> Play. Variant A (UDP 6008) + B (UDP 6009) should move."
Write-Host "Switch persona A:  .\start_motion_local.ps1 -Persona NO   (or persona.sh NO 6010 on box)"
Write-Host "Switch persona B:  persona.sh NO 6013 on box (UDP ctrl) or TCP :6014"
Write-Host "Personas: PA NO LM JK HI FG DE BC listening idle fallback"
