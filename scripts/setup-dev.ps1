$ErrorActionPreference = "Stop"
Set-Location (Resolve-Path (Join-Path $PSScriptRoot ".."))
if (Test-Path ".env") {
  Write-Host ".env already exists. Reusing its database and demo credentials."
  exit 0
}
function New-Secret([int] $Length) {
  $Buffer = New-Object byte[] $Length
  $Random = [System.Security.Cryptography.RandomNumberGenerator]::Create()
  try { $Random.GetBytes($Buffer) } finally { $Random.Dispose() }
  return ([System.BitConverter]::ToString($Buffer) -replace "-", "").ToLowerInvariant()
}
$Settings = @(
  "POSTGRES_PASSWORD=$(New-Secret 24)"
  "DEMO_SIGNING_SECRET=$(New-Secret 32)"
  "DEMO_CONTROL_SECRET=$(New-Secret 32)"
  "GRAFANA_ADMIN_PASSWORD=$(New-Secret 24)"
)
Set-Content -Path ".env" -Value $Settings -Encoding Ascii
Write-Host "Created .env. Start with docker compose up --build."
