$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$project='exchange-tests-'+[guid]::NewGuid().ToString('N').Substring(0,10)
$composeArgs=@('compose','-p',$project,'-f','compose.yaml','-f','compose.test.yaml')
Push-Location $root
try {
    & docker @composeArgs up -d --wait --wait-timeout 300 sql rabbit redis
    if($LASTEXITCODE){throw 'Test dependencies failed'}
    "IF DB_ID('Exchange') IS NULL CREATE DATABASE Exchange;" | & docker @composeArgs exec -T sql sh -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b'
    if($LASTEXITCODE){throw 'Test database creation failed'}
    Get-Content sql/001-init.sql -Raw | & docker @composeArgs exec -T sql sh -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -d Exchange'
    if($LASTEXITCODE){throw 'Test schema creation failed'}
    & docker @composeArgs up -d --build api engine market
    if($LASTEXITCODE){throw 'Test services failed'}
    & docker @composeArgs run --build --rm tests
    if($LASTEXITCODE){throw 'Infrastructure tests failed'}
} finally {
    # Only this randomly named disposable test project's volumes are removed.
    & docker @composeArgs down -v
    Pop-Location
}
