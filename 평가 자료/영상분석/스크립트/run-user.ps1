$b = Split-Path -Parent $MyInvocation.MyCommand.Path
$w = "C:\Users\khw\Desktop\V-TAG\artifacts\V-TAG-20261204-win-x64\VTag.Worker.exe"
$d = @{ road = 107; easy = 53; hard = 14 }
foreach ($v in "hard","easy","road") { foreach ($m in "bal","full") {
  $n = "$v-$m"
  powershell -ExecutionPolicy Bypass -File "$b\bench.ps1" -Worker $w -Dir $b -Name $n -Dur $d[$v] | Out-File -Encoding utf8 "$b\$n.result.json"
} }
Get-Content "$b\*-bal.result.json","$b\*-full.result.json"
