param(
    [string]$Project = 'cep-local',
    [int]$HttpsPort = 18080,
    [int]$MailpitPort = 18025,
    [string]$Subnet = '172.29.44.0/24',
    [string]$IpRange = '172.29.44.128/25',
    [string]$ProxyIp = '172.29.44.2',
    [switch]$ReuseImages
)
$ErrorActionPreference = 'Stop'
$compose = Join-Path $PSScriptRoot 'compose.yaml'
$secrets = if ($Project -eq 'cep-local') { Join-Path $PSScriptRoot '.secrets' } else { Join-Path (Join-Path $PSScriptRoot '.secrets') $Project }
$env:CEP_SECRETS_DIR = if ($Project -eq 'cep-local') { './.secrets' } else { "./.secrets/$Project" }
$env:CEP_HTTPS_PORT = [string]$HttpsPort
$env:CEP_MAILPIT_PORT = [string]$MailpitPort
$env:CEP_SUBNET = $Subnet
$env:CEP_IP_RANGE = $IpRange
$env:CEP_PROXY_IP = $ProxyIp
if (-not (Test-Path $secrets)) { New-Item -ItemType Directory -Path $secrets | Out-Null }
$env:POSTGRES_PASSWORD = if (Test-Path (Join-Path $secrets 'postgres_password')) { [IO.File]::ReadAllText((Join-Path $secrets 'postgres_password')).Trim() } else { 'reset-placeholder' }
$env:HMAC_KEY = if (Test-Path (Join-Path $secrets 'security_code_hmac')) { [IO.File]::ReadAllText((Join-Path $secrets 'security_code_hmac')).Trim() } else { 'reset-placeholder' }
if (-not $env:FRONT_DIR) { $env:FRONT_DIR = (Resolve-Path (Join-Path $PSScriptRoot '../../../../CEP-FRONT') -ErrorAction SilentlyContinue).Path }
if (-not $env:FRONT_DIR) { throw 'Defina FRONT_DIR para resetar a stack.' }
& docker compose -p $Project -f $compose down --volumes --remove-orphans
if ($LASTEXITCODE -ne 0) { throw 'docker compose down falhou.' }
Remove-Item (Join-Path $secrets 'bootstrapped'),(Join-Path $secrets 'organization_id') -ErrorAction SilentlyContinue
& (Join-Path $PSScriptRoot 'setup.ps1') -Project $Project -HttpsPort $HttpsPort -MailpitPort $MailpitPort -Subnet $Subnet -IpRange $IpRange -ProxyIp $ProxyIp -ReuseImages:$ReuseImages
if ($LASTEXITCODE -ne 0) { throw 'setup.ps1 falhou.' }
