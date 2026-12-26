$ErrorActionPreference = 'Stop'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$out = Join-Path $dir 'BattTray.exe'

& $csc /nologo /optimize+ /platform:x64 /target:winexe /out:$out `
    (Join-Path $dir 'NativeWin32.cs') `
    (Join-Path $dir 'ChimeAudio.cs') `
    (Join-Path $dir 'DeviceReaders.cs') `
    (Join-Path $dir 'TrayIcons.cs') `
    (Join-Path $dir 'Program.cs')

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$info = Get-Item $out
Write-Host "Built $out ($([math]::Round($info.Length / 1KB, 1)) KB)" -ForegroundColor Green
