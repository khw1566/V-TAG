$b = Split-Path -Parent $MyInvocation.MyCommand.Path
$old = "C:\Users\khw\Desktop\V-TAG\artifacts\V-TAG-20261204-win-x64"
$new = "C:\Users\khw\AppData\Local\Temp\claude\s\635956882913\scratchpad\worker"
$d = @{ road = 107; easy = 53.9; hard = 14.7; traffic = 180; static = 180 }
$names = $args
foreach ($f in $names) {
  $v = $f.Split("-")[0]
  foreach ($k in "old","new","new4") {
    $w = if ($k -eq "old") { $old } else { $new }
    $env:PATH = "$w;" + $env:PATH
    $n = "${f}_$k"
    powershell -ExecutionPolicy Bypass -File "$b\bench.ps1" -Worker "$w\VTag.Worker.exe" -Dir $b -Name $n -Dur $d[$v] | Out-File -Encoding utf8 "$b\$n.result.json"
    Write-Output "done $n"
  }
}
