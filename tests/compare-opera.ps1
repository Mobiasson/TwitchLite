param([int]$Root)
$all = Get-CimInstance Win32_Process | Select-Object @{n='Id';e={[int]$_.ProcessId}},@{n='Par';e={[int]$_.ParentProcessId}},Name,CommandLine
$app=[int[]]@($Root); do { $n=$app.Count; $app=[int[]]@(@($app)+@($all | Where-Object { $app -contains $_.Par } | ForEach-Object Id) | Select-Object -Unique) } while ($app.Count -gt $n)
$op=[int[]]@($all | Where-Object Name -like 'opera*' | ForEach-Object Id)
"Dota running: $([bool](Get-Process dota2 -ErrorAction SilentlyContinue)); Opera processes: $($op.Count); Twitch tab in front: $([bool](Get-Process opera -ErrorAction SilentlyContinue | Where-Object MainWindowTitle -match 'Twitch'))"
function Snap { $h=@{}; Get-Process -Id ($app+$op) -ErrorAction SilentlyContinue | ForEach-Object { if ($_.TotalProcessorTime) { $h[[int]$_.Id]=$_.TotalProcessorTime.TotalSeconds } }; $h }
foreach ($light in 0,1) {
 if ($light) { $p=New-Object IO.Pipes.NamedPipeClientStream('.',"twitchlite-$Root-1",'InOut'); $p.Connect(3000); $w=New-Object IO.StreamWriter($p); $w.AutoFlush=$true
  foreach($c in 'scale bilinear','cscale bilinear','dscale bilinear','scale-antiring 0','correct-downscaling no','linear-downscaling no','sigmoid-upscaling no','deband no','dither-depth no'){ $a=$c.Split(' '); $w.WriteLine('{"command":["set","'+$a[0]+'","'+$a[1]+'"]}') }; Start-Sleep 1 }
 $a=Snap; $sw=[Diagnostics.Stopwatch]::StartNew()
 $g=(Get-Counter '\GPU Engine(*)\Utilization Percentage' -SampleInterval 15 -MaxSamples 1 -ErrorAction SilentlyContinue).CounterSamples
 $b=Snap; $s=$sw.Elapsed.TotalSeconds
 foreach ($set in @(@($(if($light){'TwitchLite Light'}else{'TwitchLite Best'}),$app),@('Opera',$op))) { $ids=$set[1]; $cpu=0; foreach($i in $ids){ if($a.ContainsKey($i) -and $b.ContainsKey($i)){$cpu+=$b[$i]-$a[$i]} }
  $e=@{}; foreach($c in $g){ if($c.InstanceName -match 'pid_(\d+)_.*engtype_(.+)$' -and $ids -contains [int]$matches[1]){ $e[$matches[2]]+=$c.CookedValue } }
  $ram=(Get-Process -Id $ids -ErrorAction SilentlyContinue | Measure-Object PrivateMemorySize64 -Sum).Sum/1MB
  "{0}: {1:n1}% of one core = {2:n2}% of CPU; RAM {3:n0} MB; GPU {4}" -f $set[0],(100*$cpu/$s),(100*$cpu/$s/8),$ram,(($e.GetEnumerator()|Where-Object Value -gt 0.05|Sort-Object Name|ForEach-Object{"$($_.Name)=$([math]::Round($_.Value,1))"}) -join ' ') } }
