# Offline installer checks. This does not run either script, touch a real
# shortcut or scheduled task, stop a process, or write to the installation.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Test-SetupGuards([string]$File) {
    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($File, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw ($errors.Message -join [Environment]::NewLine) }
    $text = $ast.Extent.Text
    if (-not $text.Contains('$localAppData = [Environment]::GetFolderPath(''LocalApplicationData'')') -or
        -not $text.Contains('$root = Join-Path $localAppData ''MullvadSpeed''') -or
        $text -match '[A-Za-z]:\\') {
        throw 'Setup must resolve its location from the current Windows profile.'
    }

    # Load only the read-only predicates into this function's local scope.
    $functions = $ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst]
    }, $false)
    foreach ($name in 'Assert-ManagedRegistrations', 'Test-ManagedShortcut', 'Test-ManagedTask') {
        $match = @($functions | Where-Object Name -eq $name)
        if ($match.Count -ne 1) { throw "Missing setup guard $name" }
        . ([scriptblock]::Create($match[0].Extent.Text))
    }

    $ownerId = 'sample'
    $program = 'profile with spaces\Local\MullvadSpeed\Program'
    $exe = "$program\MullvadSpeed.exe"
    $startLink = 'Programs\sample.lnk'
    $legacyStartupLink = 'Startup\sample.lnk'
    $taskSid = 'sample-sid'
    $taskAccount = 'sample-account'
    $taskName = 'sample-task'
    $taskPath = '\'
    $follow = $null
    $links = @{}
    $shell = [pscustomobject]@{ Links = $links }
    Add-Member -InputObject $shell -MemberType ScriptMethod -Name CreateShortcut -Value {
        param($Path)
        return $this.Links[$Path]
    }
    function Assert-RegularPath([string]$ItemPath, [bool]$Directory) {
        if ($Directory -or -not $links.ContainsKey($ItemPath)) { throw 'Unexpected shortcut location.' }
    }
    function Test-Path([string]$LiteralPath) { return $links.ContainsKey($LiteralPath) }
    function Get-FollowTask { return $follow }
    function Export-ScheduledTask([string]$TaskPath, [string]$TaskName) {
        return '<Task><Principals><Principal><UserId>sample-sid</UserId></Principal></Principals></Task>'
    }
    function Assert-Rejected([string]$Expected) {
        try { Assert-ManagedRegistrations }
        catch {
            if ($_.Exception.Message.StartsWith($Expected)) { return }
            throw
        }
        throw "Missing expected conflict rejection ($Expected)"
    }

    Assert-ManagedRegistrations
    $links[$startLink] = @{ TargetPath = $exe; Arguments = '--show' }
    $links[$legacyStartupLink] = @{ TargetPath = $exe; Arguments = '--follow' }
    $follow = @{
        Description = $ownerId
        Actions = @(@{ CimClass = @{ CimClassName = 'MSFT_TaskExecAction' }
            Execute = $exe; Arguments = '--follow'; WorkingDirectory = $program })
        Triggers = @(@{ CimClass = @{ CimClassName = 'MSFT_TaskLogonTrigger' }; UserId = $taskSid })
        Principal = @{ LogonType = 'Interactive'; RunLevel = 'Limited' }
    }
    Assert-ManagedRegistrations
    $links[$legacyStartupLink].Arguments = '--tray'
    Assert-ManagedRegistrations

    $other = 'other\MullvadSpeed.exe'
    $links[$startLink].TargetPath = $other
    Assert-Rejected 'Shortcut path is in use'
    $links[$startLink].TargetPath = $exe
    $links[$legacyStartupLink].TargetPath = $other
    Assert-Rejected 'Startup shortcut path is in use'
    $links[$legacyStartupLink].TargetPath = $exe
    $follow.Actions[0].Execute = $other
    Assert-Rejected 'Task name is in use'
    $follow.Actions[0].Execute = $exe
    $follow.Actions[0].WorkingDirectory = 'other'
    Assert-Rejected 'Task name is in use'
    $follow.Actions[0].WorkingDirectory = $program
    $follow.Triggers[0].UserId = 'another-account'
    Assert-Rejected 'Task name is in use'
    Write-Output "PASS $([IO.Path]::GetFileName($File)) per-user location and simulated registration checks"
}

foreach ($script in 'Install.ps1', 'Uninstall.ps1') {
    Test-SetupGuards (Join-Path (Split-Path -Parent $PSScriptRoot) $script)
}
