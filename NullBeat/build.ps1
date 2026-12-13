$ErrorActionPreference = 'Stop'
$fx = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$csc = "$fx\csc.exe"
$refs = @(
  '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll',
  "/r:$fx\System.Runtime.dll", "/r:$fx\System.Runtime.WindowsRuntime.dll", "/r:$fx\System.Runtime.InteropServices.WindowsRuntime.dll",
  '/r:C:\Windows\System32\WinMetadata\Windows.Foundation.winmd',
  '/r:C:\Windows\System32\WinMetadata\Windows.Media.winmd',
  '/r:C:\Windows\System32\WinMetadata\Windows.Storage.winmd'
)
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
& $csc /nologo /platform:x64 /optimize+ /target:winexe /win32icon:"$dir\nullbeat.ico" /out:"$dir\NullBeat.exe" @refs "$dir\NullBeat.cs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Built $dir\NullBeat.exe (with built-in YTM Phone Remote + nullbeat.local mDNS)" -ForegroundColor Cyan