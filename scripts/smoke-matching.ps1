param([string]$BaseUrl='http://127.0.0.1:51880')
$ErrorActionPreference='Stop'
function Send($side,$qty,$price) {
    $body=@{symbol='BETA';side=$side;kind=0;quantity=$qty;price=$price}|ConvertTo-Json
    Invoke-RestMethod "$BaseUrl/orders" -Method Post -Headers @{'Idempotency-Key'=[guid]::NewGuid().ToString()} -ContentType application/json -Body $body
}
function Wait-Order($id,$expected) {
    for($i=0;$i -lt 100;$i++) {
        try { $o=Invoke-RestMethod "$BaseUrl/orders/$id"; if($o.status -eq $expected){return $o} } catch { if([int]$_.Exception.Response.StatusCode -ne 404){throw} }
        Start-Sleep -Milliseconds 200
    }
    throw "Order $id did not reach status $expected"
}
$a=Send 1 5 20; $b=Send 1 7 20
Wait-Order $a.orderId 0 | Out-Null
$buy=Send 0 8 20
Wait-Order $buy.orderId 2 | Out-Null
Wait-Order $a.orderId 2 | Out-Null
$remaining=Wait-Order $b.orderId 1
if($remaining.remaining -ne 4){throw 'Wrong remaining quantity'}
$fills=@((Invoke-RestMethod "$BaseUrl/executions") | Where-Object { $_.fill.taker -eq $buy.orderId })
if($fills.Count -ne 2 -or $fills[0].fill.maker -ne $a.orderId -or $fills[1].fill.maker -ne $b.orderId){throw 'FIFO failed'}
Invoke-RestMethod "$BaseUrl/orders/$($b.orderId)/cancel" -Method Post -Headers @{'Idempotency-Key'=[guid]::NewGuid().ToString()} | Out-Null
Wait-Order $b.orderId 3 | Out-Null
'PASS: RabbitMQ processing, FIFO executions, partial fill, cancellation'

