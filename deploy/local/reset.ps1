$ErrorActionPreference = 'Stop'
$compose = Join-Path $PSScriptRoot 'compose.yaml'
$secrets = Join-Path $PSScriptRoot '.secrets'
if (-not (Test-Path $secrets)) { New-Item -ItemType Directory -Path $secrets | Out-Null }
$env:POSTGRES_PASSWORD = if (Test-Path (Join-Path $secrets 'postgres_password')) { [IO.File]::ReadAllText((Join-Path $secrets 'postgres_password')).Trim() } else { 'reset-placeholder' }
$env:HMAC_KEY = if (Test-Path (Join-Path $secrets 'security_code_hmac')) { [IO.File]::ReadAllText((Join-Path $secrets 'security_code_hmac')).Trim() } else { 'reset-placeholder' }
if (-not $env:FRONT_DIR) { $env:FRONT_DIR = (Resolve-Path (Join-Path $PSScriptRoot '../../../../CEP-FRONT') -ErrorAction SilentlyContinue).Path }
if (-not $env:FRONT_DIR) { throw 'Defina FRONT_DIR para resetar a stack.' }
& docker compose -f $compose down --volumes --remove-orphans
if ($LASTEXITCODE -ne 0) { throw 'docker compose down falhou.' }
Remove-Item (Join-Path $secrets 'bootstrapped'),(Join-Path $secrets 'organization_id') -ErrorAction SilentlyContinue
& (Join-Path $PSScriptRoot 'setup.ps1')
if ($LASTEXITCODE -ne 0) { throw 'setup.ps1 falhou.' }
