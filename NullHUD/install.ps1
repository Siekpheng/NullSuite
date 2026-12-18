[CmdletBinding()]
param(
    [switch]$SkipAutostart,
    [switch]$OnlyTask,
    [switch]$CleanupLegacy
)

$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $dir 'NullHUD.exe'

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Stop-NullHudGraceful {
    param([string]$WorkDir)
    $running = Get-Process -Name 'NullHUD' -ErrorAction SilentlyContinue
    if ($running) {
        $stopFile = Join-Path $WorkDir 'nullhud.stop'
        try { New-Item -ItemType File -Path $stopFile -Force | Out-Null } catch {}
        for ($i = 0; $i -lt 16; $i++) {
            if (-not (Get-Process -Name 'NullHUD' -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 250
        }
    }
    Get-Process -Name 'NullHUD', 'KuroHUD' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}

function Register-NullHudTask {
    param([string]$TargetExe, [string]$WorkDir)
    $taskName = 'NullHUD'
    Unregister-ScheduledTask -TaskName 'TrofeoLCD' -Confirm:$false -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName 'KuroHUD' -Confirm:$false -ErrorAction SilentlyContinue

    $action = New-ScheduledTaskAction -Execute $TargetExe -WorkingDirectory $WorkDir
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
    $trigger.Delay = 'PT6S'
    $settings = New-ScheduledTaskSettingsSet `
        -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
        -RestartCount 5 -RestartInterval (New-TimeSpan -Minutes 1) `
        -ExecutionTimeLimit ([TimeSpan]::Zero)
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest

    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger `
        -Settings $settings -Principal $principal `
        -Description 'Starts native NullHUD.exe elevated at logon (Thermalright Trofeo WinUSB + Lovingcool AIO Serial).' | Out-Null
    Write-Host "  - Autostart task '$taskName' -> $TargetExe (Elevated, at logon)" -ForegroundColor Green

    Stop-NullHudGraceful -WorkDir $WorkDir
    Start-ScheduledTask -TaskName $taskName
    Write-Host "  - Started native NullHUD from $TargetExe" -ForegroundColor Green
}

if ($OnlyTask) {
    if (-not (Test-Path -LiteralPath $exe)) { throw "Missing $exe" }
    Register-NullHudTask -TargetExe $exe -WorkDir $dir
    exit 0
}

Write-Host "Installing native NullHUD from $dir ..." -ForegroundColor Cyan

if (Test-IsAdmin) {
    Stop-NullHudGraceful -WorkDir $dir
}

& (Join-Path $dir 'build.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$startDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Null'
New-Item -ItemType Directory -Path $startDir -Force | Out-Null
$wsh = New-Object -ComObject WScript.Shell
$sc = $wsh.CreateShortcut((Join-Path $startDir 'NullHUD.lnk'))
$sc.TargetPath = $exe
$sc.Arguments = '--ui'
$sc.WorkingDirectory = $dir
$sc.IconLocation = "$exe,0"
$sc.Description = 'NullHUD - Native Dual-Display Hardware Monitor & Visualizer'
$sc.Save()

Write-Host ""
Write-Host "NullHUD installed!" -ForegroundColor Green
Write-Host "  - Exe:            $exe"
Write-Host "  - Shortcut:       $(Join-Path $startDir 'NullHUD.lnk')"

if (-not $SkipAutostart) {
    if (Test-IsAdmin) {
        Register-NullHudTask -TargetExe $exe -WorkDir $dir
    } else {
        Write-Host "  - Requesting UAC elevation to register elevated startup task 'NullHUD'..." -ForegroundColor Yellow
        $psArgs = "-NoProfile -ExecutionPolicy Bypass -File `"$($MyInvocation.MyCommand.Path)`" -OnlyTask"
        try {
            $p = Start-Process -FilePath 'powershell.exe' -ArgumentList $psArgs -Verb RunAs -Wait -PassThru
            if ($p.ExitCode -eq 0) {
                Write-Host "  - Autostart task 'NullHUD' registered!" -ForegroundColor Green
            } else {
                Write-Warning "Autostart task registration returned exit code $($p.ExitCode)."
            }
        } catch {
            Write-Warning "Skipped elevated startup task registration. Run install.ps1 as Administrator later."
        }
    }
}
