param([switch]$Headless, [switch]$DatabaseOnly)
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
if (-not (Test-Path '.env')) {
    $password = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
    @(
        'BIND_HOST=127.0.0.1'
        'PORT=4317'
        'POSTGRES_PORT=55432'
        "POSTGRES_PASSWORD=$password"
        "DATABASE_URL=postgresql://ai_studio:$password@127.0.0.1:55432/ai_studio"
    ) | Set-Content -Encoding utf8NoBOM -Path '.env'
}
docker compose up -d --wait postgres
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if ($DatabaseOnly) { exit 0 }
if ($Headless) {
    dotnet run --project Studio/Studio.csproj -- --headless
} else {
    dotnet run --project Studio/Studio.csproj
}
exit $LASTEXITCODE
