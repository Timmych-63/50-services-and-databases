# ============================================================
# reset_testdata.ps1 — controlled restore of the test data.
# Re-runs the idempotent seed script (db/init/03_seed.sql) which
# starts with TRUNCATE ... RESTART IDENTITY, restoring the exact
# initial state deterministically.
# Windows PowerShell 5.1 compatible.
# ============================================================
param(
    [string]$ComposeFile = "$PSScriptRoot\..\docker-compose.yml"
)

$ErrorActionPreference = "Stop"

Write-Host "Restoring test data (docker compose exec postgres psql -f 03_seed.sql)..."
Get-Content -Raw "$PSScriptRoot\..\db\init\03_seed.sql" |
    docker compose -f $ComposeFile exec -T postgres psql --single-transaction -v ON_ERROR_STOP=1 -U shop_admin -d shopdb -f -

if ($LASTEXITCODE -ne 0) {
    Write-Error "Reset failed (exit code $LASTEXITCODE)."
}
else {
    Write-Host "Test data restored to the initial seed state."
}
