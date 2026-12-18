# Mullvad Speed Selector installer
[CmdletBinding(SupportsShouldProcess = $true)]
param([string]$PublishPath = (Join-Path $PSScriptRoot 'publish'))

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
$uninstallerSource = Join-Path $PSScriptRoot 'Uninstall.ps1'
$startMenu = [Environment]::GetFolderPath('Programs')
$startup = [Environment]::GetFolderPath('Startup')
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

function Assert-NoReparseTree([string]$DirectoryPath) {
    Assert-RegularPath $DirectoryPath $true
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($DirectoryPath)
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

function Remove-StagedProgram([string]$DirectoryPath) {
    $absolute = [IO.Path]::GetFullPath($DirectoryPath)
    if (-not $absolute.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Staged location is outside the installation directory at $absolute"
    }
    Assert-NoReparseTree $absolute
    Remove-Item -LiteralPath $absolute -Recurse -Force
}

function Write-Marker([string]$DirectoryPath) {
    [IO.File]::WriteAllText((Join-Path $DirectoryPath $ownerFile), $ownerId)
}

function Assert-ManagedUninstaller([string]$Path) {
    Assert-RegularPath $Path $false
    if (-not [IO.File]::ReadAllText($Path).Contains($ownerId)) {
        throw "Uninstaller path is in use at $Path"
    }
}

function Test-ManagedShortcut([string]$Path, [string]$Argument) {
    Assert-RegularPath $Path $false
    $shortcut = $shell.CreateShortcut($Path)
    return ($shortcut.TargetPath -ieq $exe -and $shortcut.Arguments.Trim() -ceq $Argument)
}

function Get-FollowTask {
    Get-ScheduledTask -TaskPath $taskPath -TaskName $taskName -ErrorAction SilentlyContinue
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

function Test-ExpectedTaskSettings($Task) {
    return ($Task.Settings.Enabled -and $Task.Triggers[0].Enabled -and
        -not $Task.Settings.DisallowStartIfOnBatteries -and -not $Task.Settings.StopIfGoingOnBatteries -and
        $Task.Settings.ExecutionTimeLimit -ceq 'PT0S' -and $Task.Settings.MultipleInstances -eq 'IgnoreNew')
}

function Protect-NewRoot([string]$DirectoryPath) {
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $acl = Get-Acl -LiteralPath $DirectoryPath
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($principal in @($user, $system, $administrators)) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($principal, 'FullControl',
            'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.SetAccessRule($rule)
    }
    Set-Acl -LiteralPath $DirectoryPath -AclObject $acl
}

$published = (Get-Item -LiteralPath $PublishPath).FullName
if ($published.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $root.StartsWith($published.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or $published -ieq $root) {
    throw 'Publish to a directory outside the installation directory before installing.'
}
Assert-NoReparseTree $published
Assert-RegularPath (Join-Path $published 'MullvadSpeed.exe') $false
Assert-ManagedUninstaller $uninstallerSource
if (Test-Path -LiteralPath (Join-Path $published $ownerFile)) { throw 'Use an unpublished installation copy as the package source.' }
Assert-RegularPath $localAppData $true
if (Test-Path -LiteralPath $root) { Assert-OwnedDirectory $root }
if (Test-Path -LiteralPath $program) {
    Assert-OwnedDirectory $program
    Assert-NoReparseTree $program
}
if (Test-Path -LiteralPath $data) {
    Assert-OwnedDirectory $data
    Assert-NoReparseTree $data
}
if (Test-Path -LiteralPath $uninstaller) { Assert-ManagedUninstaller $uninstaller }
Assert-Idle

$shell = New-Object -ComObject WScript.Shell
if (-not $startMenu -or -not $startup) { throw 'A current user shortcut folder is unavailable.' }
Assert-RegularPath $startMenu $true
Assert-RegularPath $startup $true
$startLink = Join-Path $startMenu $linkName
$legacyStartupLink = Join-Path $startup $linkName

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

Assert-ManagedRegistrations
if (-not $PSCmdlet.ShouldProcess($root, 'Install or update Mullvad Speed Selector and its current user logon listener')) { return }

# The installer and uninstaller share this local guard. The tray process is checked separately.
$setupLock = [Threading.Mutex]::new($false, 'Local\MullvadSpeed.Setup.88a92c4e')
$hasLock = $false
try {
    try { $hasLock = $setupLock.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $hasLock = $true }
    if (-not $hasLock) { throw 'Another setup operation is running.' }
    Assert-ManagedRegistrations
    if (-not (Test-Path -LiteralPath $root)) {
        [void][IO.Directory]::CreateDirectory($root)
        Protect-NewRoot $root
        Write-Marker $root
    }
    Assert-OwnedDirectory $root

    if (-not (Test-Path -LiteralPath $data)) {
        [void][IO.Directory]::CreateDirectory($data)
        Write-Marker $data
        $freshState = @{
            Settings = @{ Mode = 0; Approval = $false; IntervalHours = 6; ImprovementPercent = 20;
                CooldownMinutes = 90; BudgetMiB = 1536; MaxCandidates = 5; DownloadWeight = 75;
                StabilityWeight = 20; UploadWeight = 5 }
        } | ConvertTo-Json -Depth 4
        $stream = [IO.File]::Open((Join-Path $data 'state.json'), [IO.FileMode]::CreateNew)
        try {
            $writer = [IO.StreamWriter]::new($stream)
            try { $writer.Write($freshState) } finally { $writer.Dispose() }
        } finally { $stream.Dispose() }
    }
    Assert-OwnedDirectory $data

    $operation = [Guid]::NewGuid().ToString('N')
    $stage = Join-Path $root ('.program-stage-' + $operation)
    $backup = Join-Path $root ('.program-backup-' + $operation)
    $uninstallStage = Join-Path $root ('.uninstall-stage-' + $operation)
    $uninstallBackup = Join-Path $root ('.uninstall-backup-' + $operation)
    $startLinkStage = Join-Path $startMenu ('.mullvad-speed-' + $operation + '.lnk')
    $legacyLinkBackup = Join-Path $startup ('.mullvad-speed-' + $operation + '.backup')
    $placed = $false
    $uninstallPlaced = $false
    $startLinkCreated = $false
    $taskRegistered = $false
    $previousTaskXml = $null
    try {
        [void][IO.Directory]::CreateDirectory($stage)
        foreach ($entry in Get-ChildItem -LiteralPath $published -Force) {
            Copy-Item -LiteralPath $entry.FullName -Destination $stage -Recurse
        }
        Write-Marker $stage
        Assert-RegularPath (Join-Path $stage 'MullvadSpeed.exe') $false
        [IO.File]::Copy($uninstallerSource, $uninstallStage)
        if (-not (Test-Path -LiteralPath $startLink)) {
            $shortcut = $shell.CreateShortcut($startLinkStage)
            $shortcut.TargetPath = $exe
            $shortcut.Arguments = '--show'
            $shortcut.WorkingDirectory = $program
            $shortcut.Description = 'Mullvad Speed Selector'
            $shortcut.Save()
        }
        Assert-ManagedRegistrations
        Assert-Idle -StopListener
        if (Test-Path -LiteralPath $program) {
            Assert-OwnedDirectory $program
            [IO.Directory]::Move($program, $backup)
        }
        [IO.Directory]::Move($stage, $program)
        $placed = $true
        if (Test-Path -LiteralPath $uninstaller) {
            Assert-ManagedUninstaller $uninstaller
            [IO.File]::Replace($uninstallStage, $uninstaller, $uninstallBackup)
        } else { [IO.File]::Move($uninstallStage, $uninstaller) }
        $uninstallPlaced = $true
        if (Test-Path -LiteralPath $startLinkStage) {
            [IO.File]::Move($startLinkStage, $startLink)
            $startLinkCreated = $true
        }

        $existingTask = Get-FollowTask
        if ($existingTask -and -not (Test-ManagedTask $existingTask)) {
            throw "Task name is in use at $taskPath$taskName"
        }
        if (-not $existingTask -or -not (Test-ExpectedTaskSettings $existingTask)) {
            if ($existingTask) {
                $previousTaskXml = Export-ScheduledTask -TaskPath $taskPath -TaskName $taskName
            }
            $action = New-ScheduledTaskAction -Execute $exe -Argument '--follow' -WorkingDirectory $program
            $trigger = New-ScheduledTaskTrigger -AtLogon -User $taskSid
            $principal = New-ScheduledTaskPrincipal -UserId $taskSid -LogonType Interactive -RunLevel Limited
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
            Register-ScheduledTask -TaskPath $taskPath -TaskName $taskName -Action $action -Trigger $trigger `
                -Principal $principal -Settings $settings -Description $ownerId -Force:([bool]$existingTask) | Out-Null
            $taskRegistered = $true
            $installedTask = Get-FollowTask
            if (-not (Test-ManagedTask $installedTask) -or -not (Test-ExpectedTaskSettings $installedTask)) {
                throw 'The installed logon listener task could not be verified.'
            }
        }
        if (Test-Path -LiteralPath $legacyStartupLink) {
            if ((Test-ManagedShortcut $legacyStartupLink '--follow') -or (Test-ManagedShortcut $legacyStartupLink '--tray')) {
                [IO.File]::Move($legacyStartupLink, $legacyLinkBackup)
            } else { throw "Startup shortcut changed during installation at $legacyStartupLink" }
        }
    } catch {
        if (Test-Path -LiteralPath $legacyLinkBackup) {
            if (-not (Test-Path -LiteralPath $legacyStartupLink)) {
                [IO.File]::Move($legacyLinkBackup, $legacyStartupLink)
            } else { Write-Warning "The previous Startup shortcut remains at $legacyLinkBackup" }
        }
        if ($taskRegistered) {
            try {
                $currentTask = Get-FollowTask
                if ($currentTask -and -not (Test-ManagedTask $currentTask)) {
                    throw 'The logon listener task changed before rollback.'
                }
                if ($previousTaskXml) {
                    Register-ScheduledTask -TaskPath $taskPath -TaskName $taskName -Xml $previousTaskXml -Force | Out-Null
                } elseif ($currentTask) {
                    Unregister-ScheduledTask -TaskPath $taskPath -TaskName $taskName -Confirm:$false
                }
            } catch { Write-Warning "Task rollback needs attention at $taskPath$taskName" }
        }
        if ($startLinkCreated -and (Test-Path -LiteralPath $startLink)) {
            if (Test-ManagedShortcut $startLink '--show') {
                [IO.File]::Delete($startLink)
            }
        }
        if ($uninstallPlaced) {
            Assert-ManagedUninstaller $uninstaller
            if (Test-Path -LiteralPath $uninstallBackup) {
                [IO.File]::Replace($uninstallBackup, $uninstaller, [NullString]::Value)
            } else { [IO.File]::Delete($uninstaller) }
        }
        if ($placed) {
            Assert-Idle -StopListener
            Assert-OwnedDirectory $program
            Remove-StagedProgram $program
        }
        if (Test-Path -LiteralPath $backup) { [IO.Directory]::Move($backup, $program) }
        throw
    } finally {
        [IO.File]::Delete($startLinkStage)
        [IO.File]::Delete($uninstallStage)
        if (Test-Path -LiteralPath $stage) { Remove-StagedProgram $stage }
    }

    [IO.File]::Delete($legacyLinkBackup)
    [IO.File]::Delete($uninstallBackup)

    if (Test-Path -LiteralPath $backup) {
        try {
            Assert-OwnedDirectory $backup
            Remove-StagedProgram $backup
        } catch { Write-Warning "The old program backup remains at $backup" }
    }

    Write-Output ([pscustomobject]@{ Program = $exe; Data = $data; StartMenu = $startLink;
        LogonTask = $taskPath + $taskName; Uninstall = $uninstaller })
} finally {
    if ($hasLock) { $setupLock.ReleaseMutex() }
    $setupLock.Dispose()
}
