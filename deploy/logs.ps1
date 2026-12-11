# Open live API logs (Dozzle) for both prod VMs in the browser via SSH tunnels.
#   auction-api -> http://localhost:9991   bot-api -> http://localhost:9992
# Prereq (once per VM): copy the updated compose file, then
#   cd /var/www/fantasy-league && sudo docker compose up -d dozzle
# Ctrl+C in this window closes the tunnels.
#   .\logs.ps1               both VMs
#   .\logs.ps1 -Only auction just auction-api
param([ValidateSet("auction", "bot")][string]$Only)
$key = "$env:USERPROFILE\.ssh\oracle_fanpools"
$tunnels = @(
    @{ Name = "auction"; Host = "129.158.251.107"; Port = 9991 },
    @{ Name = "bot";     Host = "150.230.161.34";  Port = 9992 }
) | Where-Object { -not $Only -or $_.Name -eq $Only }
$procs = foreach ($t in $tunnels) {
    Start-Process ssh -ArgumentList "-i `"$key`" -N -L $($t.Port):localhost:9999 ubuntu@$($t.Host)" -NoNewWindow -PassThru
}
Start-Sleep -Seconds 3
foreach ($t in $tunnels) { Start-Process "http://localhost:$($t.Port)" }
Write-Host "Tunnels open: $(($tunnels | ForEach-Object { "$($_.Name) :$($_.Port)" }) -join ', '). Close this window to stop."
try { Wait-Process -Id ($procs | ForEach-Object Id) } finally { $procs | Stop-Process -ErrorAction SilentlyContinue }
