<#
.SYNOPSIS
    Creates a local .env from .env.example with securely generated secrets.

.DESCRIPTION
    Never overwrites an existing .env. Generates DB_PASSWORD, RABBITMQ_PASS and
    AES_KEY with a cryptographically secure RNG instead of relying on someone
    hand-typing (or copy-pasting with stray characters into) a value. .env stays
    gitignored and is never printed to the console by this script.

.EXAMPLE
    ./scripts/setup-env.ps1
#>

$ErrorActionPreference = "Stop"

$repoRoot    = Split-Path -Parent $PSScriptRoot
$envPath     = Join-Path $repoRoot ".env"
$examplePath = Join-Path $repoRoot ".env.example"

if (Test-Path $envPath) {
    Write-Host ".env ja existe em $envPath - nada foi alterado." -ForegroundColor Yellow
    Write-Host "Para recriar do zero, apague o arquivo e rode este script novamente."
    exit 0
}

if (-not (Test-Path $examplePath)) {
    throw ".env.example nao encontrado em $examplePath"
}

# Uses GetBytes(byte[]) via Create(), not the static Fill(), for compatibility
# with Windows PowerShell 5.1 (not just PowerShell 7+/pwsh).
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()

function New-RandomSecret([int]$Length = 24) {
    $bytes = New-Object byte[] $Length
    $rng.GetBytes($bytes)
    # Base64 with the characters docker-compose / connection strings dislike
    # stripped out, so the value is always safe to interpolate:
    #   ';' / '=' / '"'  -> break ADO.NET connection strings
    #   '$'              -> docker-compose re-interpolates "$x" inside a value
    #                       pulled from .env as ANOTHER variable reference
    #                       (e.g. a password containing "$p" silently becomes
    #                       "<password-without-$p>" with a logged warning,
    #                       and the container never gets the real password)
    return [Convert]::ToBase64String($bytes) -replace '[;="/+$]', ''
}

function New-AesKeyBase64 {
    $bytes = New-Object byte[] 32
    $rng.GetBytes($bytes)
    return [Convert]::ToBase64String($bytes)
}

$dbPassword   = New-RandomSecret
$rabbitPass   = New-RandomSecret
$aesKey       = New-AesKeyBase64

$content = Get-Content -Path $examplePath -Raw -Encoding UTF8
$content = $content -replace 'DB_PASSWORD=.*',   "DB_PASSWORD=$dbPassword"
$content = $content -replace 'RABBITMQ_PASS=.*',  "RABBITMQ_PASS=$rabbitPass"
$content = $content -replace 'AES_KEY=.*',        "AES_KEY=$aesKey"

Set-Content -Path $envPath -Value $content -Encoding utf8 -NoNewline

Write-Host ".env criado em $envPath com DB_PASSWORD, RABBITMQ_PASS e AES_KEY gerados aleatoriamente." -ForegroundColor Green
Write-Host "Os valores nao sao exibidos aqui de proposito. Nunca commite o .env (ja esta no .gitignore)."
Write-Host "Rode 'docker-compose up --build' em seguida."
