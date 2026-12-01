# Prints Tray Todo's resource use: working set, private bytes, threads, handles, CPU over 10 s,
# total CPU since start (startup cost when idle), and whether WinForms is loaded. Usage: powershell -File scripts/measure.ps1 [-Label text]
param([string]$Label = "")
$p = Get-Process TrayTodo -ErrorAction Stop | Select-Object -First 1
$c1 = $p.TotalProcessorTime.TotalMilliseconds
Start-Sleep -Seconds 10
$p.Refresh()
$c2 = $p.TotalProcessorTime.TotalMilliseconds
$winforms = [bool]($p.Modules | Where-Object { $_.ModuleName -eq 'System.Windows.Forms.dll' })
"{0,-28} WS {1,6:N1} MB | private {2,6:N1} MB | threads {3,3} | handles {4,5} | CPU/10s {5,4:N0} ms | total CPU {6,5:N0} ms | WinForms {7}" -f `
  $Label, ($p.WorkingSet64/1MB), ($p.PrivateMemorySize64/1MB), $p.Threads.Count, $p.HandleCount, ($c2-$c1), $c2, $winforms
