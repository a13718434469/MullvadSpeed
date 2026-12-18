# Mullvad Speed Selector uninstaller
[CmdletBinding(SupportsShouldProcess = $true)]
param([switch]$RemoveData)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$ownerId = 'MullvadSpeed-88a92c4e-9945-4bd8-b5b0-6da26c7f071d'
$ownerFile = '.mullvad-speed-owner'
$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
if ($localAppData -notmatch '^[A-Za-z]:\\' -or -not (Test-Path -LiteralPath $localAppData -PathType Container)) {
    throw 'The current user local application data directory is unavailable.'
}
$root = Join-Path $localAppData 'MullvadSpeed'
$program = Join-Path $root 'Program'
$data = Join-Path $root 'Data'
$exe = Join-Path $program 'MullvadSpeed.exe'
$uninstaller = Join-Path $root 'Uninstall.ps1'
$linkName = 'Mullvad Speed Selector.lnk'
$taskName = 'Mullvad Speed Selector - Follow'
$taskPath = '\'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$taskSid = $identity.User.Value
$taskAccount = $identity.Name
$identity.Dispose()

function Assert-RegularPath([string]$ItemPath, [bool]$Directory) {
    $entry = Get-Item -Force -LiteralPath $ItemPath
    if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $entry.PSIsContainer -ne $Directory) {
        throw "Unexpected file type at $ItemPath"
    }
}

function Assert-OwnedDirectory([string]$DirectoryPath) {
    Assert-RegularPath $DirectoryPath $true
    $marker = Join-Path $DirectoryPath $ownerFile
    Assert-RegularPath $marker $false
    if ([IO.File]::ReadAllText($marker).Trim() -cne $ownerId) {
        throw "Installation owner marker does not match at $DirectoryPath"
    }
}

function Assert-RemovableTree([string]$DirectoryPath) {
    $absolute = [IO.Path]::GetFullPath($DirectoryPath)
    if (-not $absolute.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Removal location is outside the installation directory at $absolute"
    }
    Assert-OwnedDirectory $absolute
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($absolute)
    while ($pending.Count -gt 0) {
        foreach ($child in Get-ChildItem -Force -LiteralPath $pending.Pop()) {
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Directory contains a redirect at $($child.FullName)"
            }
            if ($child.PSIsContainer) { $pending.Push($child.FullName) }
        }
    }
}

function Assert-Idle([switch]$StopListener) {
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $image = [regex]::Escape($exe)
    $listenerCommand = '^(?i:"' + $image + '"|' + $image + ')\s+--follow\s*$'
    $listeners = @()
    foreach ($instance in Get-CimInstance Win32_Process -Filter "Name = 'MullvadSpeed.exe'") {
        if ($instance.ExecutablePath -and $instance.ExecutablePath -ine $exe) {
            if ($instance.SessionId -eq $session) {
                throw 'Mullvad Speed Selector is already running from a different directory.'
            }
            continue
        }
        if (-not $instance.ExecutablePath -or $instance.SessionId -ne $session -or
            $instance.CommandLine -cnotmatch $listenerCommand -or -not $instance.CreationDate) {
            throw 'Exit Mullvad Speed Selector from its tray menu and wait for it to finish before running setup.'
        }
        $owner = Invoke-CimMethod -InputObject $instance -MethodName GetOwnerSid
        if ($owner.ReturnValue -ne 0 -or $owner.Sid -cne $sid) {
            throw 'Cannot verify ownership of a running Mullvad Speed Selector listener.'
        }
        $listeners += $instance
    }
    if (-not $StopListener) { return }

    foreach ($listener in $listeners) {
        try { $process = [Diagnostics.Process]::GetProcessById($listener.ProcessId) }
        catch [ArgumentException] { continue }
        try {
            # Hold the verified process handle to avoid targeting a reused PID.
            [void]$process.Handle
            $fresh = Get-CimInstance Win32_Process -Filter ("ProcessId = " + $listener.ProcessId)
            if (-not $fresh) { continue }
            if ($fresh.CreationDate -ne $listener.CreationDate -or $fresh.SessionId -ne $session -or
                $fresh.ExecutablePath -ine $exe -or $fresh.CommandLine -cnotmatch $listenerCommand) {
                throw 'The startup listener changed during setup. Try again.'
            }
            $process.Kill()
            if (-not $process.WaitForExit(5000)) { throw 'The startup listener did not exit.' }
        } finally { $process.Dispose() }
    }
}

function Test-ManagedTask($Task) {
    if (-not $Task -or $Task.Description -cne $ownerId -or @($Task.Actions).Count -ne 1 -or
        @($Task.Triggers).Count -ne 1) { return $false }
    $action = $Task.Actions[0]
    $trigger = $Task.Triggers[0]
    $matchesDefinition = ($action.CimClass.CimClassName -ceq 'MSFT_TaskExecAction' -and
        $action.Execute -ieq $exe -and $action.Arguments -ceq '--follow' -and
        $action.WorkingDirectory -ieq $program -and
        $trigger.CimClass.CimClassName -ceq 'MSFT_TaskLogonTrigger' -and
        $trigger.UserId -iin @($taskSid, $taskAccount) -and
        $Task.Principal.LogonType -eq 'Interactive' -and $Task.Principal.RunLevel -eq 'Limited')
    if (-not $matchesDefinition) { return $false }
    try {
        # CIM can display the principal as an unqualified user name. The task XML retains its SID.
        [xml]$definition = Export-ScheduledTask -TaskPath $taskPath -TaskName $taskName
        return ($definition.Task.Principals.Principal.UserId -ieq $taskSid)
    } catch { return $false }
}

function Test-ManagedShortcut([string]$Path, [string]$Argument) {
    Assert-RegularPath $Path $false
    $shortcut = $shell.CreateShortcut($Path)
    return ($shortcut.TargetPath -ieq $exe -and $shortcut.Arguments.Trim() -ceq $Argument)
}

function Get-FollowTask {
    Get-ScheduledTask -TaskPath $taskPath -TaskName $taskName -ErrorAction SilentlyContinue
}

function Assert-ManagedRegistrations {
    if ((Test-Path -LiteralPath $startLink) -and -not (Test-ManagedShortcut $startLink '--show')) {
        throw "Shortcut path is in use at $startLink"
    }
    if ((Test-Path -LiteralPath $legacyStartupLink) -and
        -not (Test-ManagedShortcut $legacyStartupLink '--follow') -and
        -not (Test-ManagedShortcut $legacyStartupLink '--tray')) {
        throw "Startup shortcut path is in use at $legacyStartupLink"
    }
    $existingTask = Get-FollowTask
    if ($existingTask -and -not (Test-ManagedTask $existingTask)) {
        throw "Task name is in use at $taskPath$taskName"
    }
}

if (-not (Test-Path -LiteralPath $root)) {
    Write-Output 'Mullvad Speed Selector is already absent.'
    return
}
Assert-RegularPath $localAppData $true
Assert-OwnedDirectory $root
Assert-Idle
$shell = New-Object -ComObject WScript.Shell
$startMenu = [Environment]::GetFolderPath('Programs')
$startup = [Environment]::GetFolderPath('Startup')
if (-not $startMenu -or -not $startup) { throw 'A current user shortcut folder is unavailable.' }
Assert-RegularPath $startMenu $true
Assert-RegularPath $startup $true
$startLink = Join-Path $startMenu $linkName
$legacyStartupLink = Join-Path $startup $linkName
Assert-ManagedRegistrations

$operation = if ($RemoveData) { 'Uninstall Mullvad Speed Selector and delete its data' } else { 'Uninstall Mullvad Speed Selector and retain its data' }
if (-not $PSCmdlet.ShouldProcess($root, $operation)) { return }

$setupLock = [Threading.Mutex]::new($false, 'Local\MullvadSpeed.Setup.88a92c4e')
$hasLock = $false
try {
    try { $hasLock = $setupLock.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $hasLock = $true }
    if (-not $hasLock) { throw 'Another setup operation is running.' }
    Assert-OwnedDirectory $root
    Assert-ManagedRegistrations
    Assert-Idle -StopListener

    $programLocations = @()
    if (Test-Path -LiteralPath $program) { $programLocations += $program }
    foreach ($entry in Get-ChildItem -LiteralPath $root -Force) {
        if ($entry.PSIsContainer -and $entry.Name -cmatch '^\.program-(backup|stage)-[0-9a-f]{32}$' -and
            -not ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
            (Test-Path -LiteralPath (Join-Path $entry.FullName $ownerFile))) {
            $programLocations += $entry.FullName
        }
    }
    foreach ($folder in $programLocations) { Assert-RemovableTree $folder }
    if ($RemoveData -and (Test-Path -LiteralPath $data)) { Assert-RemovableTree $data }

    $followTask = Get-FollowTask
    if ($followTask) {
        if (Test-ManagedTask $followTask) {
            Unregister-ScheduledTask -TaskPath $taskPath -TaskName $taskName -Confirm:$false
        } else { Write-Warning "Preserved a scheduled task that belongs to another program at $taskPath$taskName" }
    }

    $shortcutSpecs = @(
        @{ Folder = $startMenu; Arguments = @('--show') },
        @{ Folder = $startup; Arguments = @('--follow', '--tray') }
    )
    foreach ($spec in $shortcutSpecs) {
        if (-not $spec.Folder) { continue }
        Assert-RegularPath $spec.Folder $true
        $linkPath = Join-Path $spec.Folder $linkName
        if (-not (Test-Path -LiteralPath $linkPath)) { continue }
        Assert-RegularPath $linkPath $false
        $shortcut = $shell.CreateShortcut($linkPath)
        if ($shortcut.TargetPath -ieq $exe -and $spec.Arguments -ccontains $shortcut.Arguments.Trim()) {
            Remove-Item -LiteralPath $linkPath -Force
        } else { Write-Warning "Preserved a shortcut that belongs to another program at $linkPath" }
    }

    foreach ($folder in $programLocations) { Remove-Item -LiteralPath $folder -Recurse -Force }
    if ($RemoveData -and (Test-Path -LiteralPath $data)) { Remove-Item -LiteralPath $data -Recurse -Force }

    if (Test-Path -LiteralPath $data) {
        Write-Output "Mullvad Speed Selector was uninstalled. Retained data at $data"
        return
    }

    if (Test-Path -LiteralPath $uninstaller) {
        Assert-RegularPath $uninstaller $false
        if ([IO.File]::ReadAllText($uninstaller).Contains($ownerId)) {
            Remove-Item -LiteralPath $uninstaller -Force
        }
    }
    $remaining = @(Get-ChildItem -LiteralPath $root -Force)
    if ($remaining.Count -eq 1 -and $remaining[0].Name -ceq $ownerFile) {
        Remove-Item -LiteralPath (Join-Path $root $ownerFile) -Force
        [IO.Directory]::Delete($root, $false)
    }
    Write-Output 'Mullvad Speed Selector was uninstalled.'
} finally {
    if ($hasLock) { $setupLock.ReleaseMutex() }
    $setupLock.Dispose()
}
