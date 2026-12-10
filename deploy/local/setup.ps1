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
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$compose = Join-Path $PSScriptRoot 'compose.yaml'
$secrets = if ($Project -eq 'cep-local') { Join-Path $PSScriptRoot '.secrets' } else { Join-Path (Join-Path $PSScriptRoot '.secrets') $Project }
$env:CEP_SECRETS_DIR = if ($Project -eq 'cep-local') { './.secrets' } else { "./.secrets/$Project" }
$env:CEP_HTTPS_PORT = [string]$HttpsPort
$env:CEP_MAILPIT_PORT = [string]$MailpitPort
$env:CEP_SUBNET = $Subnet
$env:CEP_IP_RANGE = $IpRange
$env:CEP_PROXY_IP = $ProxyIp
$url = "https://localhost:$HttpsPort"
if (-not $env:FRONT_DIR) { throw 'Defina FRONT_DIR com o caminho absoluto do CEP-FRONT.' }
if (-not (Test-Path (Join-Path $env:FRONT_DIR 'Dockerfile'))) { throw 'FRONT_DIR precisa apontar para o CEP-FRONT com Dockerfile.' }
$frontCheckout = $env:FRONT_DIR
if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw 'Git não encontrado.' }
$unmergedFrontFiles = @(git -C $frontCheckout ls-files -u)
if ($LASTEXITCODE -ne 0) { throw 'FRONT_DIR precisa apontar para um checkout Git do CEP-FRONT.' }
if ($unmergedFrontFiles.Count -gt 0) {
    $frontArchive = Join-Path $secrets 'front-head.tar'
    $frontBuildDir = Join-Path $secrets 'front-head'
    $frontBuildPath = [IO.Path]::GetFullPath($frontBuildDir)
    $secretsPath = [IO.Path]::GetFullPath($secrets).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $frontBuildPath.StartsWith($secretsPath, [StringComparison]::OrdinalIgnoreCase)) { throw 'Diretório temporário fora da pasta de segredos.' }
    if (Test-Path $frontBuildDir) { Remove-Item -LiteralPath $frontBuildDir -Recurse -Force }
    New-Item -ItemType Directory -Path $frontBuildDir | Out-Null
    & git -C $frontCheckout archive --format=tar HEAD -o $frontArchive
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao exportar HEAD do CEP-FRONT.' }
    & tar -xf $frontArchive -C $frontBuildDir
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao extrair HEAD do CEP-FRONT.' }
    Remove-Item -LiteralPath $frontArchive
    $env:FRONT_DIR = $frontBuildDir
    Write-Host 'CEP-FRONT tem conflitos locais; o build usa o HEAD versionado desse checkout.'
}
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
$orgAdminEmail = Ensure-Secret 'org_admin_email' { 'adm@exemplo.test' }
$orgAdminPassword = Ensure-Secret 'org_admin_password' { New-RandomHex 20 }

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
    & docker compose -p $Project -f $compose @arguments
    if ($LASTEXITCODE -ne 0) { throw "docker compose falhou: $($arguments -join ' ')" }
}
function Api([string]$method, [string]$path, $body = $null, [string]$token = '', [bool]$allowBadRequest = $false) {
    $responsePath = Join-Path $secrets 'response.tmp'
    $headersPath = Join-Path $secrets 'headers.tmp'
    $args = @('-k','-sS','-o',$responsePath,'-D',$headersPath,'-w','%{http_code}','-X',$method,
        '-H',"Origin: $url",'-H','X-CEP-Web-Session: 1')
    if ($token) { $args += @('-H',"Authorization: Bearer $token") }
    if ($null -ne $body) {
        $bodyPath = Join-Path $secrets 'request.tmp'
        [IO.File]::WriteAllText($bodyPath, ($body | ConvertTo-Json -Depth 10 -Compress), (New-Object Text.UTF8Encoding($false)))
        $args += @('-H','Content-Type: application/json; charset=utf-8','--data-binary',"@$bodyPath")
    }
    $status = & curl.exe @args "$url$path"
    if ($LASTEXITCODE -ne 0 -or ([int]$status -ge 400 -and -not ($allowBadRequest -and [int]$status -eq 400))) {
        $detail = if (Test-Path $responsePath) { [IO.File]::ReadAllText($responsePath) } else { '' }
        throw "API $method $path retornou HTTP $status. $detail"
    }
    $headers = [IO.File]::ReadAllText($headersPath)
    $content = [IO.File]::ReadAllText($responsePath)
    Remove-Item $responsePath,$headersPath -ErrorAction SilentlyContinue
    if ($null -ne $body) { Remove-Item $bodyPath -ErrorAction SilentlyContinue }
    $data = if ($content) { $content | ConvertFrom-Json } else { $null }
    return @{ Data = $data; Headers = $headers; Status = [int]$status }
}

function Get-MailpitInvitationCode([string]$email, [string[]]$ignoredIds = @()) {
    $mailUrl = "http://localhost:$MailpitPort/api/v1"
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $messages = Invoke-RestMethod -Uri "$mailUrl/messages?limit=100" -Method Get
        foreach ($message in @($messages.messages)) {
            if ($ignoredIds -contains $message.ID) { continue }
            if (-not (@($message.To | Where-Object { $_.Address -eq $email }).Count)) { continue }
            $detail = Invoke-RestMethod -Uri "$mailUrl/message/$($message.ID)" -Method Get
            # Windows PowerShell 5.1 pode interpretar o JSON UTF-8 do Mailpit como ANSI.
            if ($detail.Text -match '(?m)^C\S*digo de ativa\S*o:\s*([A-Za-z0-9-]+)') {
                return $Matches[1]
            }
        }
        Start-Sleep -Seconds 1
    }
    throw "Convite para $email não chegou ao Mailpit."
}

Push-Location $root
try {
    Compose @('config','--quiet')
    if ($ReuseImages) { Compose @('up','-d','--wait') }
    else { Compose @('up','--build','-d','--wait') }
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
    $timeSettings = (Api 'GET' '/api/v1/time-control/settings' $null $token).Data
    if (-not $timeSettings.automaticEnabled) {
        Api 'PATCH' '/api/v1/time-control/settings' @{
            version = $timeSettings.version
            toleranceMinutes = $timeSettings.toleranceMinutes
            automaticEnabled = $true
        } $token | Out-Null
    }
    $orgs = (Api 'GET' '/api/v1/admin/organizations?pageSize=100' $null $token).Data
    $org = @($orgs.items) | Where-Object slug -eq 'cep-local' | Select-Object -First 1
    if (-not $org) {
        $org = (Api 'POST' '/api/v1/admin/organizations' @{ name = 'Conceito Engenharia'; slug = 'cep-local'; initialAdminEmail = $orgAdminEmail } $token).Data
    }
    $organizationId = $org.id
    [IO.File]::WriteAllText((Join-Path $secrets 'organization_id'), [string]$organizationId)
    $sync = (Api 'POST' "/api/v1/organization/time-control/synchronizations?organizationId=$organizationId&full=true" $null $token).Data
    $monday = (Api 'GET' "/api/v1/organization/time-control/external-identities?organizationId=$organizationId&source=monday&pageSize=100" $null $token).Data
    $vr = (Api 'GET' "/api/v1/organization/time-control/external-identities?organizationId=$organizationId&source=vrMais&pageSize=100" $null $token).Data
    if ($monday.total -ne 45 -or $vr.total -ne 38) { throw "Diretórios incompletos: Monday=$($monday.total), VR=$($vr.total)." }
    if (@($sync.sources | Where-Object { $_.timeRecordReceivedCount -gt 0 }).Count -lt 2) { throw 'Sincronização não importou horas das duas fontes.' }
    $orgUsers = (Api 'GET' "/api/v1/admin/organizations/$organizationId/users?pageSize=100" $null $token).Data
    if (-not (@($orgUsers.items | Where-Object email -eq $orgAdminEmail).Count)) {
        $adminInvitations = (Api 'GET' "/api/v1/admin/organizations/$organizationId/invitations" $null $token).Data
        $pendingAdmin = @($adminInvitations | Where-Object { $_.email -eq $orgAdminEmail -and -not $_.acceptedAt }) | Select-Object -First 1
        $ignoredIds = @()
        if ($pendingAdmin) {
            $ignoredIds = @((Invoke-RestMethod -Uri "http://localhost:$MailpitPort/api/v1/messages?limit=100").messages | ForEach-Object { $_.ID })
            Api 'POST' "/api/v1/admin/organizations/$organizationId/invitations/$($pendingAdmin.id)/resend" $null $token | Out-Null
        }
        $code = Get-MailpitInvitationCode $orgAdminEmail $ignoredIds
        Api 'POST' '/api/v1/auth/invitations/activate' @{ email = $orgAdminEmail; code = $code; displayName = 'Administração Conceito'; password = $orgAdminPassword } | Out-Null
    }
    $orgLogin = Api 'POST' '/api/v1/auth/web/login' @{ email = $orgAdminEmail; password = $orgAdminPassword }
    if (-not $orgLogin.Data.accessToken) { throw 'ADM da organização não conseguiu autenticar.' }
    $roster = (Get-Content (Join-Path $root 'tools/fake-sources/scenarios.json') -Raw -Encoding UTF8 | ConvertFrom-Json).people
    $mapped = (Api 'GET' "/api/v1/organization/time-control/people?organizationId=$organizationId&pageSize=100" $null $token).Data
    $cltCreated = 0
    $newlyAssociatedEmails = @{}
    foreach ($person in $roster | Where-Object kind -eq 'CLT') {
        if (@($mapped.items | Where-Object email -eq $person.email).Count) { continue }
        $mondayIdentity = @($monday.items | Where-Object email -eq $person.email) | Select-Object -First 1
        $vrIdentity = @($vr.items | Where-Object email -eq $person.email) | Select-Object -First 1
        if (-not $mondayIdentity -or -not $vrIdentity) { throw "Identidades CLT ausentes para $($person.email)." }
        Api 'POST' "/api/v1/organization/time-control/people/invitations?organizationId=$organizationId" @{
            email = $person.email; displayName = $person.name; employmentType = 'clt'
            mondayIdentityId = $mondayIdentity.id; vrMaisIdentityId = $vrIdentity.id
        } $token | Out-Null
        $cltCreated++
        $newlyAssociatedEmails[$person.email] = $true
    }
    $pjCreated = 0
    foreach ($person in $roster | Where-Object kind -eq 'PJ') {
        if (@($mapped.items | Where-Object email -eq $person.email).Count) { continue }
        $mondayIdentity = @($monday.items | Where-Object email -eq $person.email) | Select-Object -First 1
        if (-not $mondayIdentity) { throw "Identidade Monday PJ ausente para $($person.email)." }
        Api 'POST' "/api/v1/organization/time-control/people/invitations?organizationId=$organizationId" @{
            email = $person.email; displayName = $person.name; employmentType = 'pj'
            mondayIdentityId = $mondayIdentity.id
        } $token | Out-Null
        $pjCreated++
        $newlyAssociatedEmails[$person.email] = $true
    }
    $organizationUsers = (Api 'GET' "/api/v1/admin/organizations/$organizationId/users?pageSize=100" $null $token).Data
    $invitations = (Api 'GET' "/api/v1/admin/organizations/$organizationId/invitations" $null $token).Data
    $activated = 0
    foreach ($person in $roster) {
        if (@($organizationUsers.items | Where-Object email -eq $person.email).Count) { continue }
        $pending = @($invitations | Where-Object { $_.email -eq $person.email -and -not $_.acceptedAt -and -not $_.revokedAt }) |
            Sort-Object createdAt -Descending | Select-Object -First 1
        if (-not $pending) { throw "Convite pendente não encontrado para $($person.email)." }
        $ignoredIds = @()
        if (-not $newlyAssociatedEmails.ContainsKey($person.email)) {
            $ignoredIds = @((Invoke-RestMethod -Uri "http://localhost:$MailpitPort/api/v1/messages?limit=100").messages | ForEach-Object { $_.ID })
            Api 'POST' "/api/v1/admin/organizations/$organizationId/invitations/$($pending.id)/resend" $null $token | Out-Null
        }
        $code = Get-MailpitInvitationCode $person.email $ignoredIds
        Api 'POST' '/api/v1/auth/invitations/activate' @{
            email = $person.email; code = $code; displayName = $person.name; password = $orgAdminPassword
        } | Out-Null
        $activated++
    }
    Write-Host "CEP Local: $url"
    Write-Host "Mailpit: http://localhost:$MailpitPort"
    Write-Host 'Avisos automáticos locais: ligados; acompanhe na caixa do app. E-mails do ambiente aparecem no Mailpit.'
    Write-Host "Credenciais: $secrets\admin_email e $secrets\admin_password"
    Write-Host "ADM Conceito: $secrets\org_admin_email e $secrets\org_admin_password"
    Write-Host "Sincronização: Monday=$($monday.total) identidades; VR=$($vr.total); horas recebidas $((@($sync.sources) | ForEach-Object { $_.timeRecordReceivedCount }) -join ', ')."
    Write-Host "Associações CLT criadas: $cltCreated; PJ criadas: $pjCreated."
    Write-Host "Contas fictícias ativadas nesta execução: $activated; senha compartilhada com o ADM Conceito."
    Write-Host 'Certificado local não confiável no host: aceite a exceção do navegador apenas para localhost.'
}
finally {
    $env:FRONT_DIR = $frontCheckout
    Pop-Location
}
