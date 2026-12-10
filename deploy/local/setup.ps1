param()
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$compose = Join-Path $PSScriptRoot 'compose.yaml'
$secrets = Join-Path $PSScriptRoot '.secrets'
$url = 'https://localhost:18080'
if (-not $env:FRONT_DIR) { throw 'Defina FRONT_DIR com o caminho absoluto do CEP-FRONT.' }
if (-not (Test-Path (Join-Path $env:FRONT_DIR 'Dockerfile'))) { throw 'FRONT_DIR precisa apontar para o CEP-FRONT com Dockerfile.' }
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker não encontrado.' }
if (-not (Get-Command curl.exe -ErrorAction SilentlyContinue)) { throw 'curl.exe não encontrado.' }
if (-not (Test-Path $secrets)) { New-Item -ItemType Directory -Path $secrets | Out-Null }

function New-RandomHex([int]$bytes) {
    $buffer = New-Object byte[] $bytes
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($buffer) } finally { $rng.Dispose() }
    return [BitConverter]::ToString($buffer).Replace('-', '').ToLowerInvariant()
}
function New-RandomBase64([int]$bytes) {
    $buffer = New-Object byte[] $bytes
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($buffer) } finally { $rng.Dispose() }
    return [Convert]::ToBase64String($buffer)
}
function Ensure-Secret([string]$name, [scriptblock]$generate) {
    $path = Join-Path $secrets $name
    if (-not (Test-Path $path)) {
        [IO.File]::WriteAllText($path, (& $generate), (New-Object Text.UTF8Encoding($false)))
    }
    return [IO.File]::ReadAllText($path).Trim()
}
$env:POSTGRES_PASSWORD = Ensure-Secret 'postgres_password' { New-RandomHex 24 }
$env:HMAC_KEY = Ensure-Secret 'security_code_hmac' { New-RandomBase64 32 }
$adminEmail = Ensure-Secret 'admin_email' { 'admin@exemplo.test' }
$adminPassword = Ensure-Secret 'admin_password' { New-RandomHex 20 }

$cert = Join-Path $secrets 'local.crt'
$key = Join-Path $secrets 'local.key'
$openssl = Get-Command openssl -ErrorAction SilentlyContinue
if (-not $openssl) { throw 'OpenSSL é necessário para gerar o certificado local.' }
$newCert = -not ((Test-Path $cert) -and (Test-Path $key))
if (-not $newCert) {
    & $openssl.Source x509 -checkend 86400 -noout -in $cert
    $newCert = $LASTEXITCODE -ne 0
}
if ($newCert) {
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $openssl.Source req -x509 -newkey rsa:2048 -nodes -days 30 -keyout $key -out $cert -subj '/CN=localhost' -addext 'subjectAltName=DNS:localhost,DNS:fake-sources,IP:127.0.0.1' -addext 'basicConstraints=critical,CA:TRUE' 2>$null }
    finally { $ErrorActionPreference = $previousErrorAction }
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao gerar certificado local.' }
}

function Compose([string[]]$arguments) {
    & docker compose -f $compose @arguments
    if ($LASTEXITCODE -ne 0) { throw "docker compose falhou: $($arguments -join ' ')" }
}
function Api([string]$method, [string]$path, $body = $null, [string]$token = '') {
    $responsePath = Join-Path $secrets 'response.tmp'
    $headersPath = Join-Path $secrets 'headers.tmp'
    $args = @('-k','-sS','-o',$responsePath,'-D',$headersPath,'-w','%{http_code}','-X',$method,
        '-H','Origin: https://localhost:18080','-H','X-CEP-Web-Session: 1')
    if ($token) { $args += @('-H',"Authorization: Bearer $token") }
    if ($null -ne $body) {
        $bodyPath = Join-Path $secrets 'request.tmp'
        [IO.File]::WriteAllText($bodyPath, ($body | ConvertTo-Json -Depth 10 -Compress), (New-Object Text.UTF8Encoding($false)))
        $args += @('-H','Content-Type: application/json','--data-binary',"@$bodyPath")
    }
    $status = & curl.exe @args "$url$path"
    if ($LASTEXITCODE -ne 0 -or [int]$status -ge 400) {
        $detail = if (Test-Path $responsePath) { [IO.File]::ReadAllText($responsePath) } else { '' }
        throw "API $method $path retornou HTTP $status. $detail"
    }
    $headers = [IO.File]::ReadAllText($headersPath)
    $content = [IO.File]::ReadAllText($responsePath)
    Remove-Item $responsePath,$headersPath -ErrorAction SilentlyContinue
    if ($null -ne $body) { Remove-Item $bodyPath -ErrorAction SilentlyContinue }
    $data = if ($content) { $content | ConvertFrom-Json } else { $null }
    return @{ Data = $data; Headers = $headers }
}

Push-Location $root
try {
    Compose @('config','--quiet')
    Compose @('up','--build','--force-recreate','-d','--wait')
    Compose @('exec','-T','postgres','psql','-U','cep_api','-d','cep_api','-v','ON_ERROR_STOP=1','-c',"INSERT INTO allowed_email_domains (domain) VALUES ('exemplo.test') ON CONFLICT (domain) DO UPDATE SET is_enabled = true")
    $marker = Join-Path $secrets 'bootstrapped'
    if (-not (Test-Path $marker)) {
        $env:BootstrapAdmin__Email = $adminEmail
        $env:BootstrapAdmin__Password = $adminPassword
        try { Compose @('run','--rm','-e','BootstrapAdmin__Email','-e','BootstrapAdmin__Password','api','bootstrap-admin') }
        finally { Remove-Item Env:BootstrapAdmin__Email,Env:BootstrapAdmin__Password -ErrorAction SilentlyContinue }
        [IO.File]::WriteAllText($marker, 'ok')
    }
    $login = Api 'POST' '/api/v1/auth/web/login' @{ email = $adminEmail; password = $adminPassword }
    if ($login.Headers -notmatch '__Host-cep-session=') { throw 'Login não retornou o cookie seguro __Host-cep-session.' }
    $token = $login.Data.accessToken
    $orgs = (Api 'GET' '/api/v1/admin/organizations?pageSize=100' $null $token).Data
    $org = @($orgs.items) | Where-Object slug -eq 'cep-local' | Select-Object -First 1
    if (-not $org) {
        $org = (Api 'POST' '/api/v1/admin/organizations' @{ name = 'CEP Local'; slug = 'cep-local'; initialAdminEmail = 'organizacao@exemplo.test' } $token).Data
    }
    $organizationId = $org.id
    [IO.File]::WriteAllText((Join-Path $secrets 'organization_id'), [string]$organizationId)
    $sync = (Api 'POST' "/api/v1/organization/time-control/synchronizations?organizationId=$organizationId&full=true" $null $token).Data
    $monday = (Api 'GET' "/api/v1/organization/time-control/external-identities?organizationId=$organizationId&source=monday&pageSize=100" $null $token).Data
    $vr = (Api 'GET' "/api/v1/organization/time-control/external-identities?organizationId=$organizationId&source=vrMais&pageSize=100" $null $token).Data
    if ($monday.total -lt 9 -or $vr.total -lt 7) { throw "Diretórios incompletos: Monday=$($monday.total), VR=$($vr.total)." }
    if (@($sync.sources | Where-Object { $_.timeRecordReceivedCount -gt 0 }).Count -lt 2) { throw 'Sincronização não importou horas das duas fontes.' }
    Write-Host "CEP Local: $url"
    Write-Host 'Mailpit: http://localhost:18025'
    Write-Host "Credenciais: $secrets\admin_email e $secrets\admin_password"
    Write-Host "Sincronização: Monday=$($monday.total) identidades; VR=$($vr.total); horas recebidas $((@($sync.sources) | ForEach-Object { $_.timeRecordReceivedCount }) -join ', ')."
    Write-Host 'Certificado local não confiável no host: aceite a exceção do navegador apenas para localhost.'
}
finally { Pop-Location }
