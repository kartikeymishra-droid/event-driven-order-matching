param([string]$BaseUrl = 'http://127.0.0.1:51880')
$ErrorActionPreference='Stop'
Invoke-RestMethod "$BaseUrl/ready" | Out-Null
$headers=@{'Idempotency-Key'=[guid]::NewGuid().ToString()}
$body='{"symbol":"ALFA","side":0,"kind":0,"quantity":10,"price":12.50}'
$a=Invoke-RestMethod "$BaseUrl/orders" -Method Post -Headers $headers -ContentType application/json -Body $body
$b=Invoke-RestMethod "$BaseUrl/orders" -Method Post -Headers $headers -ContentType application/json -Body $body
if($a.commandId -ne $b.commandId){throw 'Duplicate ID mismatch'}
try {
    Invoke-RestMethod "$BaseUrl/orders" -Method Post -Headers $headers -ContentType application/json -Body $body.Replace('10,','11,') | Out-Null
    throw 'Expected conflict'
} catch { if([int]$_.Exception.Response.StatusCode -ne 409){throw} }
$status=Invoke-RestMethod "$BaseUrl/commands/$($a.commandId)"
if($status.status -notin @('Accepted','Processed')){throw 'Wrong status'}
'PASS: readiness, SQL acceptance, identical-key replay, conflicting-key 409, command lookup'
