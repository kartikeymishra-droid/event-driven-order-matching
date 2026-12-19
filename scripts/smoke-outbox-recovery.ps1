param([string]$BaseUrl='http://127.0.0.1:51880')
$ErrorActionPreference='Stop'
try {
    docker compose stop rabbit
    if($LASTEXITCODE){throw 'Rabbit stop failed'}
    Start-Sleep -Seconds 2
    $key=[guid]::NewGuid().ToString()
    $accepted=Invoke-RestMethod "$BaseUrl/orders" -Method Post -Headers @{'Idempotency-Key'=$key} -ContentType application/json -Body '{"symbol":"BETA","side":0,"kind":1,"quantity":1,"price":null}'
    $pending=Invoke-RestMethod "$BaseUrl/commands/$($accepted.commandId)"
    if($pending.status -ne 'Accepted'){throw 'Expected durable pending command during broker outage'}
} finally {
    docker compose start rabbit
    if($LASTEXITCODE){throw 'Rabbit restart failed'}
}
for($i=0;$i -lt 300;$i++) {
    $command=Invoke-RestMethod "$BaseUrl/commands/$($accepted.commandId)"
    if($command.status -eq 'Processed'){ 'PASS: accepted during broker outage; outbox recovered after restart'; return }
    Start-Sleep -Milliseconds 200
}
throw 'Outbox recovery timeout'
