param([string]$Worker, [string]$Dir, [string]$Name, [double]$Dur = 180)
$ErrorActionPreference = "Stop"
$db = Join-Path $Dir "$Name.db"
Remove-Item "$db*" -Force -ErrorAction SilentlyContinue
$job = & $Worker enqueue $db (Join-Path $Dir "$Name.json")
if ($LASTEXITCODE -ne 0) { throw "enqueue failed: $job" }
$cores = [Environment]::ProcessorCount
$sw = [Diagnostics.Stopwatch]::StartNew()
$p = Start-Process -FilePath $Worker -ArgumentList "run", "`"$db`"" -PassThru -NoNewWindow
$wc = 0; $null = $p.Handle
$peakWs = 0; $peakFf = 0; $samples = 0; $ffCpu = @{}
while (!$p.HasExited) {
  try { $p.Refresh(); if ($p.WorkingSet64 -gt $peakWs) { $peakWs = $p.WorkingSet64 }; $wc = $p.TotalProcessorTime.TotalSeconds } catch {}
  $ff = Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'" | Where-Object { $_.ParentProcessId -eq $p.Id }
  $ws = 0
  foreach ($f in $ff) {
    $ws += $f.WorkingSetSize
    $ffCpu[$f.ProcessId] = ($f.KernelModeTime + $f.UserModeTime) / 1e7
  }
  if ($ws -gt $peakFf) { $peakFf = $ws }
  $samples++
  Start-Sleep -Milliseconds 400
}
$sw.Stop()
$workerCpu = $wc
$ffTotal = ($ffCpu.Values | Measure-Object -Sum).Sum
$wall = $sw.Elapsed.TotalSeconds
$status = & $Worker status $db
$counts = ""
[pscustomobject]@{
  name = $Name; exit = $p.ExitCode; wall_s = [math]::Round($wall, 1); video_s = $Dur
  speed_x = [math]::Round($Dur / $wall, 2)
  worker_cpu_s = [math]::Round($workerCpu, 1); ffmpeg_cpu_s = [math]::Round($ffTotal, 1)
  avg_cpu_pct_of_machine = [math]::Round(100 * ($workerCpu + $ffTotal) / ($wall * $cores), 1)
  peak_worker_mb = [math]::Round($peakWs / 1MB, 0); peak_ffmpeg_mb = [math]::Round($peakFf / 1MB, 0)
  status = ($status -join " | "); tables = $counts
} | ConvertTo-Json
