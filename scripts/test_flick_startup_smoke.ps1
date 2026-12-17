<#
.SYNOPSIS
Installs a Flick Setup, launches the real installed app the way a user does, and proves the
main window actually draws and responds. Collects a screenshot, the Flick log, the UI
Automation tree size and, if the UI thread hangs, managed stacks of every thread.
#>
param(
    [Parameter(Mandatory)] [string]$SetupFile,
    [Parameter(Mandatory)] [string]$EvidenceDirectory,
    [string]$Label = 'install',
    [int]$ObserveSeconds = 25,
    [switch]$LaunchedBySetup,
    [switch]$SkipInstall,
    # JSON object merged into settings.json before launch (e.g. '{"SoundModuleEnabled":true}').
    [string]$SettingsPatch = '',
    [string[]]$LaunchArguments = @(),
    # Launch Flick.exe a second time after this many seconds (0 = never), the way a user
    # opens Flick from Start while it already runs in the tray.
    [int]$SecondLaunchAfterSeconds = 0,
    # Run this Flick.exe (a source build) instead of the installed one.
    [string]$ExePath = '',
    # Fail unless the window's UI Automation names / flick.log contain these texts.
    [string[]]$ExpectUiText = @(),
    [string[]]$ExpectLogText = @(),
    [switch]$ExpectHidden
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory $EvidenceDirectory -Force | Out-Null
Add-Type -Namespace Native -Name User32 -MemberDefinition @'
[DllImport("user32.dll", SetLastError=true)] public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
[DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr hWnd);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
[DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
public static IntPtr FindProcessWindow(int targetPid)
{
    IntPtr visible = IntPtr.Zero;
    IntPtr fallback = IntPtr.Zero;
    EnumWindows((hWnd, lParam) =>
    {
        uint pid;
        GetWindowThreadProcessId(hWnd, out pid);
        if (pid == (uint)targetPid)
        {
            if (IsWindowVisible(hWnd)) { visible = hWnd; return false; }
            if (fallback == IntPtr.Zero) fallback = hWnd;
        }
        return true;
    }, IntPtr.Zero);
    return visible != IntPtr.Zero ? visible : fallback;
}
public struct RECT { public int Left, Top, Right, Bottom; }
'@
try { [void][Native.User32]::SetProcessDpiAwarenessContext([IntPtr](-4)) } catch {}
Add-Type -AssemblyName System.Drawing, System.Windows.Forms, UIAutomationClient, UIAutomationTypes

$installDirectory = Join-Path $env:LOCALAPPDATA 'Programs\Flick'
$exe = Join-Path $installDirectory 'Flick.exe'
if ($ExePath) { $exe = (Resolve-Path $ExePath).Path; $installDirectory = Split-Path $exe; $SkipInstall = $true }
if (-not $SkipInstall) {
    $setupLog = Join-Path $EvidenceDirectory "$Label-setup.log"
    Write-Host "[$Label] Installing $SetupFile"
    $setup = Start-Process -FilePath $SetupFile -PassThru -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$setupLog`"")
    if (-not $setup.WaitForExit(300000)) { throw "[$Label] Setup did not finish in five minutes" }
    Write-Host "[$Label] Setup exit code $($setup.ExitCode)"
}
if (-not (Test-Path $exe)) { throw "[$Label] Flick.exe missing" }

if ($SettingsPatch) {
    $settingsFile = Join-Path $env:LOCALAPPDATA 'LocalClip\settings.json'
    New-Item -ItemType Directory (Split-Path $settingsFile) -Force | Out-Null
    $settings = @{}
    if (Test-Path $settingsFile) {
        $existing = Get-Content $settingsFile -Raw | ConvertFrom-Json
        if ($existing) {
            foreach ($prop in $existing.PSObject.Properties) { $settings[$prop.Name] = $prop.Value }
        }
    }
    $patch = $SettingsPatch | ConvertFrom-Json
    if ($patch) {
        foreach ($prop in $patch.PSObject.Properties) { $settings[$prop.Name] = $prop.Value }
    }
    $settings | ConvertTo-Json -Depth 20 | Set-Content $settingsFile -Encoding utf8
    Write-Host "[$Label] Patched settings: $SettingsPatch"
}

if (-not $LaunchedBySetup) {
    Get-Process Flick -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "[$Label] Already running: $($_.Id)" }
    if ($LaunchArguments.Count) { Start-Process -FilePath $exe -WorkingDirectory $installDirectory -ArgumentList $LaunchArguments | Out-Null }
    else { Start-Process -FilePath $exe -WorkingDirectory $installDirectory | Out-Null }
}

$samples = [System.Collections.Generic.List[object]]::new()
$process = $null
$lastHwnd = [IntPtr]::Zero
for ($i = 0; $i -lt $ObserveSeconds; $i++) {
    Start-Sleep -Seconds 1
    if ($SecondLaunchAfterSeconds -gt 0 -and $i -eq $SecondLaunchAfterSeconds) {
        Write-Host "[$Label] Second launch (opening Flick while it runs)"
        Start-Process -FilePath $exe -WorkingDirectory $installDirectory | Out-Null
    }
    # The first instance owns the window; a second launch hands over and exits.
    $process = Get-Process Flick -ErrorAction SilentlyContinue | Sort-Object StartTime | Select-Object -First 1
    if (-not $process) { $samples.Add([pscustomobject]@{ t = $i; alive = $false }); continue }
    $process.Refresh()
    $hwnd = $process.MainWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) {
        # A hidden (tray) window has no MainWindowHandle; find it by title or process ID.
        $hwnd = [Native.User32]::FindWindow($null, 'Flick')
        if ($hwnd -eq [IntPtr]::Zero) {
            $hwnd = [Native.User32]::FindProcessWindow($process.Id)
        }
    }
    $ok = $false; $hung = $null
    if ($hwnd -ne [IntPtr]::Zero) {
        $lastHwnd = $hwnd
        $r = [IntPtr]::Zero
        $ok = [Native.User32]::SendMessageTimeout($hwnd, 0, [IntPtr]::Zero, [IntPtr]::Zero, 2, 2000, [ref]$r) -ne [IntPtr]::Zero
        $hung = [Native.User32]::IsHungAppWindow($hwnd)
    }
    $samples.Add([pscustomobject]@{ t = $i; alive = $true; pid = $process.Id; hwnd = [int64]$hwnd; title = $process.MainWindowTitle; visible = ($hwnd -ne [IntPtr]::Zero -and [Native.User32]::IsWindowVisible($hwnd)); responds = $ok; hung = $hung; ws = [math]::Round($process.WorkingSet64 / 1MB); threads = $process.Threads.Count })
}
$samples | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
$samples | ConvertTo-Json | Set-Content (Join-Path $EvidenceDirectory "$Label-samples.json")

# Screenshot of the whole desktop.
$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$bitmap = [System.Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
$bitmap.Save((Join-Path $EvidenceDirectory "$Label-desktop.png"), [System.Drawing.Imaging.ImageFormat]::Png)
$graphics.Dispose(); $bitmap.Dispose()

$verdict = 'unknown'
if ($process -and -not $process.HasExited -and $lastHwnd -ne [IntPtr]::Zero) {
    $hwnd = $lastHwnd
    # Window-only capture (PW_RENDERFULLCONTENT) independent of what is on top.
    $rect = [Native.User32+RECT]::new()
    [void][Native.User32]::GetWindowRect($hwnd, [ref]$rect)
    $w = [math]::Max(1, $rect.Right - $rect.Left); $h = [math]::Max(1, $rect.Bottom - $rect.Top)
    $wb = [System.Drawing.Bitmap]::new($w, $h)
    $wg = [System.Drawing.Graphics]::FromImage($wb)
    $hdc = $wg.GetHdc()
    [void][Native.User32]::PrintWindow($hwnd, $hdc, 2)
    $wg.ReleaseHdc($hdc)
    $wb.Save((Join-Path $EvidenceDirectory "$Label-window.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    # Distinct colours in a coarse grid: a blank grey window has almost none.
    $colours = [System.Collections.Generic.HashSet[int]]::new()
    for ($y = 0; $y -lt $h; $y += 6) { for ($x = 0; $x -lt $w; $x += 6) { [void]$colours.Add($wb.GetPixel($x, $y).ToArgb()) } }
    $wg.Dispose(); $wb.Dispose()
    Write-Host "[$Label] Window $w x $h, distinct sampled colours: $($colours.Count)"

    $uiaCount = -1
    try {
        $element = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
        $all = $element.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $uiaCount = $all.Count
        $names = @($all | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -First 200)
        $names | Set-Content (Join-Path $EvidenceDirectory "$Label-uia-names.txt")
    } catch { Write-Host "[$Label] UI Automation failed: $($_.Exception.Message)" }
    Write-Host "[$Label] UI Automation descendants: $uiaCount"
    $last = $samples[$samples.Count - 1]
    $anyVisible = @($samples | Where-Object { $_.visible }).Count -gt 0
    if ($ExpectHidden) {
        $verdict = if ($anyVisible) { 'VISIBLE-WHEN-HIDDEN' } elseif (-not $last.responds) { 'HUNG' } else { 'OK' }
    }
    else {
        $verdict = if (-not $last.responds) { 'HUNG' } elseif (-not $last.visible) { 'HIDDEN' } elseif ($colours.Count -lt 8 -or $uiaCount -lt 10) { 'BLANK' } else { 'OK' }
    }
}
elseif (-not $process -or $process.HasExited) { $verdict = 'EXITED' }
elseif ($ExpectHidden) {
    $anyVisible = @($samples | Where-Object { $_.visible }).Count -gt 0
    $verdict = if ($anyVisible) { 'VISIBLE-WHEN-HIDDEN' } else { 'OK' }
}
else { $verdict = 'NO-WINDOW' }
$logFile = Join-Path $env:LOCALAPPDATA 'LocalClip\logs\flick.log'
$logText = if (Test-Path $logFile) { Get-Content $logFile -Raw } else { '' }
$uiText = if (Test-Path (Join-Path $EvidenceDirectory "$Label-uia-names.txt")) { Get-Content (Join-Path $EvidenceDirectory "$Label-uia-names.txt") -Raw } else { '' }
foreach ($text in $ExpectUiText) { if ($verdict -eq 'OK' -and -not $uiText.Contains($text)) { Write-Host "[$Label] Missing UI text: $text"; $verdict = 'MISSING-UI-TEXT' } }
foreach ($text in $ExpectLogText) { if ($verdict -eq 'OK' -and -not $logText.Contains($text)) { Write-Host "[$Label] Missing log text: $text"; $verdict = 'MISSING-LOG-TEXT' } }
Write-Host "[$Label] VERDICT: $verdict"
Set-Content (Join-Path $EvidenceDirectory "$Label-verdict.txt") $verdict

if ($process -and -not $process.HasExited) {
    try {
        & dotnet-stack report -p $process.Id *> (Join-Path $EvidenceDirectory "$Label-stacks.txt")
        Write-Host "[$Label] Managed stacks captured"
    } catch { Write-Host "[$Label] dotnet-stack failed: $($_.Exception.Message)" }
    Get-CimInstance Win32_Process -Filter "ParentProcessId=$($process.Id)" | Select-Object ProcessId, Name, CommandLine |
        Format-List | Out-String | Set-Content (Join-Path $EvidenceDirectory "$Label-children.txt")
}

$logs = Join-Path $env:LOCALAPPDATA 'LocalClip\logs'
if (Test-Path $logs) { Copy-Item "$logs\*" $EvidenceDirectory -Force; Get-Content (Join-Path $logs 'flick.log') -Tail 80 -ErrorAction SilentlyContinue | Write-Host }
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-15) } -ErrorAction SilentlyContinue |
    Where-Object { $_.ProviderName -match '\.NET Runtime|Application Error|Windows Error Reporting' } |
    Select-Object TimeCreated, ProviderName, Id, Message | Format-List | Out-String -Width 400 |
    Set-Content (Join-Path $EvidenceDirectory "$Label-events.txt")
Get-Content (Join-Path $EvidenceDirectory "$Label-events.txt") | Select-Object -First 80 | Write-Host
