param([string]$BaseUrl='http://127.0.0.1:5280',[string]$MarketUrl='http://127.0.0.1:5281')
$ErrorActionPreference='Stop'
function Wait-Command($id) {
    for($i=0;$i -lt 200;$i++) { $c=Invoke-RestMethod "$BaseUrl/commands/$id"; if($c.status -eq 'Processed'){return $c}; Start-Sleep -Milliseconds 100 }
    throw "Command $id timed out"
}
function Place($side,$quantity,$price,$kind=0) {
    $key=[guid]::NewGuid().ToString()
    $body=@{symbol='BETA';side=$side;kind=$kind;quantity=$quantity;price=$price}|ConvertTo-Json
    $response=Invoke-RestMethod "$BaseUrl/orders" -Method Post -Headers @{'Idempotency-Key'=$key} -ContentType application/json -Body $body
    Wait-Command $response.commandId | Out-Null
    return @{response=$response;key=$key;body=$body}
}
# Freshly started services need a moment.
for($i=0;$i -lt 60;$i++) {
    try { Invoke-RestMethod "$BaseUrl/ready" | Out-Null; Invoke-RestMethod "$MarketUrl/books/BETA" | Out-Null; break }
    catch { if($i -eq 59){throw}; Start-Sleep -Seconds 1 }
}
# BETA must be empty so results are independent of old synthetic liquidity.
$book=Invoke-RestMethod "$MarketUrl/books/BETA"
if(@($book.bids).Count -or @($book.asks).Count){throw 'Demo requires an empty BETA book. Cancel existing BETA orders first.'}
$a=Place 1 5 20; $b=Place 1 7 20; $buy=Place 0 8 20
$fills=@((Invoke-RestMethod "$BaseUrl/executions")|Where-Object {$_.fill.taker -eq $buy.response.orderId})
if($fills.Count -ne 2 -or $fills[0].fill.maker -ne $a.response.orderId -or $fills[1].fill.maker -ne $b.response.orderId){throw 'FIFO assertion failed'}
$partial=Invoke-RestMethod "$BaseUrl/orders/$($b.response.orderId)"
if($partial.remaining -ne 4){throw 'Partial fill assertion failed'}
$cancel=Invoke-RestMethod "$BaseUrl/orders/$($b.response.orderId)/cancel" -Method Post -Headers @{'Idempotency-Key'=[guid]::NewGuid().ToString()}
if((Wait-Command $cancel.commandId).outcome -ne 'Cancelled'){throw 'Cancel failed'}
$supply=Place 1 2 21; $market=Place 0 5 $null 1
$marketOrder=Invoke-RestMethod "$BaseUrl/orders/$($market.response.orderId)"
if($marketOrder.status -ne 3 -or $marketOrder.remaining -ne 3){throw 'Market IOC failed'}
$duplicate=Invoke-RestMethod "$BaseUrl/orders" -Method Post -Headers @{'Idempotency-Key'=$market.key} -ContentType application/json -Body $market.body
if($duplicate.orderId -ne $market.response.orderId){throw 'Idempotency failed'}
$before=ConvertTo-Json @(Invoke-RestMethod "$BaseUrl/executions") -Depth 8 -Compress
docker compose restart engine
if($LASTEXITCODE){throw 'Engine restart failed'}
# A no-liquidity IOC wakes replay without adding executions.
$wake=Place 0 1 $null 1
$after=ConvertTo-Json @(Invoke-RestMethod "$BaseUrl/executions") -Depth 8 -Compress
if($before -ne $after){throw 'Restart changed executions'}
# Rebuild disposable Redis by restarting only this project's projection/container.
$previousSnapshot=Invoke-RestMethod "$MarketUrl/books/BETA"
docker compose exec -T redis redis-cli DEL market:version market:snapshot | Out-Null
docker compose restart market
if($LASTEXITCODE){throw 'Projection restart failed'}
for($i=0;$i -lt 100;$i++) {
    try { $snapshot=Invoke-RestMethod "$MarketUrl/books/BETA"; if($snapshot.version -ge $previousSnapshot.version){break} } catch { if($i -eq 99){throw} }
    Start-Sleep -Milliseconds 200
}
if(-not $snapshot -or $snapshot.version -lt $previousSnapshot.version){throw 'Projection rebuild version timed out'}
'PASS: FIFO, partial fills, cancel, insufficient-liquidity IOC, HTTP duplicate, engine restart, Redis projection recovery'
