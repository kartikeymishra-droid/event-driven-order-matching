$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    docker compose up -d --wait --wait-timeout 300 sql rabbit redis
    if ($LASTEXITCODE) { throw 'Infrastructure startup failed' }
    'IF DB_ID(''Exchange'') IS NULL CREATE DATABASE Exchange;' | docker compose exec -T sql sh -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b'
    if ($LASTEXITCODE) { throw 'Database creation failed' }
    Get-Content sql/001-init.sql -Raw | docker compose exec -T sql sh -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -d Exchange'
    if ($LASTEXITCODE) { throw 'Schema initialization failed' }
} finally { Pop-Location }
