param([Parameter(Mandatory = $true)][string]$PackagePath)
$ErrorActionPreference = 'Stop'
$resolvedPackage = (Resolve-Path -LiteralPath $PackagePath).Path
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($resolvedPackage, 0)

function Read-Shortcuts {
    $view = $database.OpenView("SELECT Shortcut,Directory_,Name,Component_,Target,WkDir FROM Shortcut")
    try {
        $view.Execute()
        while ($record = $view.Fetch()) {
            [pscustomobject]@{
                Shortcut = $record.StringData(1)
                Directory = $record.StringData(2)
                Name = $record.StringData(3)
                Component = $record.StringData(4)
                Target = $record.StringData(5)
                WorkingDirectory = $record.StringData(6)
            }
        }
    }
    finally {
        $view.Close()
    }
}

function Read-FeatureComponents {
    $view = $database.OpenView("SELECT Feature_,Component_ FROM FeatureComponents")
    try {
        $view.Execute()
        while ($record = $view.Fetch()) {
            [pscustomobject]@{ Feature = $record.StringData(1); Component = $record.StringData(2) }
        }
    }
    finally {
        $view.Close()
    }
}

function Read-Table([string]$sql, [scriptblock]$mapper) {
    # Empty MSI tables are not emitted, so a missing table is a legitimate "no rows" result.
    try {
        $view = $database.OpenView($sql)
    }
    catch {
        return @()
    }
    try {
        $rows = @()
        $view.Execute()
        while ($record = $view.Fetch()) { $rows += (& $mapper $record) }
        return $rows
    }
    finally {
        $view.Close()
    }
}

$shortcuts = @(Read-Shortcuts)
$desktop = @($shortcuts | Where-Object { $_.Directory -eq 'DesktopFolder' })
if ($desktop.Count -ne 1) { throw "Expected one DesktopFolder shortcut, found $($desktop.Count)." }
if ($desktop[0].Name -notmatch '(?i)^Mosaic(?:\.lnk)?$') { throw "Unexpected desktop shortcut name: $($desktop[0].Name)" }
if ($desktop[0].Target -notmatch '(?i)MOSAIC(?:~1)?\.EXE|Mosaic\.Desktop\.exe') { throw "Unexpected desktop shortcut target: $($desktop[0].Target)" }
if ($desktop[0].WorkingDirectory -ne 'INSTALLFOLDER') { throw "Unexpected desktop shortcut working directory: $($desktop[0].WorkingDirectory)" }

$features = @(Read-FeatureComponents)
$owned = @($features | Where-Object { $_.Component -eq $desktop[0].Component -and $_.Feature -eq 'Application' })
if ($owned.Count -ne 1) { throw 'Desktop shortcut component is not owned by the Application feature.' }

# 登录启动项必须由卸载专用自定义动作清理：RemoveRegistry 表只在组件安装时执行，卸载时不执行。
$customActions = @(Read-Table "SELECT Action,Type,Source,Target FROM CustomAction" {
    param($record)
    [pscustomobject]@{
        Action = $record.StringData(1)
        Type = $record.IntegerData(2)
        Source = $record.StringData(3)
        Target = $record.StringData(4)
    }
})
$cleanupAction = @($customActions | Where-Object { $_.Action -eq 'RemoveStartupRegistration' })
if ($cleanupAction.Count -ne 1) { throw "RemoveStartupRegistration custom action is missing." }
if ($cleanupAction[0].Type -ne 1025) { throw "RemoveStartupRegistration must be type 1025 (deferred DLL, impersonated, check), found $($cleanupAction[0].Type)." }
if ($cleanupAction[0].Source -ne 'MosaicActions') { throw "RemoveStartupRegistration must come from the MosaicActions binary, found '$($cleanupAction[0].Source)'." }
if ($cleanupAction[0].Target -ne 'RemoveStartupRegistration') { throw "RemoveStartupRegistration must target the same DLL entry, found '$($cleanupAction[0].Target)'." }

$executeSequence = @(Read-Table "SELECT Action,Condition,Sequence FROM InstallExecuteSequence" {
    param($record)
    [pscustomobject]@{
        Action = $record.StringData(1)
        Condition = $record.StringData(2)
        Sequence = $record.IntegerData(3)
    }
})
$cleanupRow = @($executeSequence | Where-Object { $_.Action -eq 'RemoveStartupRegistration' })
if ($cleanupRow.Count -ne 1) { throw "RemoveStartupRegistration is not scheduled in InstallExecuteSequence." }
if ($cleanupRow[0].Condition -ne 'REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE') {
    throw "RemoveStartupRegistration condition must be REMOVE=""ALL"" AND NOT UPGRADINGPRODUCTCODE, found '$($cleanupRow[0].Condition)'."
}
$removeRegistryValues = @($executeSequence | Where-Object { $_.Action -eq 'RemoveRegistryValues' })
$removeFiles = @($executeSequence | Where-Object { $_.Action -eq 'RemoveFiles' })
if ($removeRegistryValues.Count -ne 1 -or $removeFiles.Count -ne 1) { throw 'Standard removal actions are missing from InstallExecuteSequence.' }
if ($cleanupRow[0].Sequence -ge $removeRegistryValues[0].Sequence -or $cleanupRow[0].Sequence -ge $removeFiles[0].Sequence) {
    throw "RemoveStartupRegistration (sequence $($cleanupRow[0].Sequence)) must run before RemoveRegistryValues ($($removeRegistryValues[0].Sequence)) and RemoveFiles ($($removeFiles[0].Sequence))."
}

# RemoveRegistry 表不得再承载登录启动项清理（表为空时 MSI 不会输出该表）。
$removals = @(Read-Table "SELECT RemoveRegistry,Root,``Key``,Name,Component_ FROM RemoveRegistry" {
    param($record)
    [pscustomobject]@{
        RemoveRegistry = $record.StringData(1)
        Root = $record.IntegerData(2)
        Key = $record.StringData(3)
        Name = $record.StringData(4)
        Component = $record.StringData(5)
    }
})
$runRemoval = @($removals | Where-Object { $_.Key -eq 'Software\Microsoft\Windows\CurrentVersion\Run' -and $_.Name -eq 'Mosaic' })
$ownershipRemoval = @($removals | Where-Object { $_.Key -eq 'Software\Mosaic\Startup' -and $_.Name -eq 'DataRoot' })
if ($runRemoval.Count -ne 0 -or $ownershipRemoval.Count -ne 0) {
    throw "RemoveRegistry must not carry login startup cleanup (found $($runRemoval.Count) run, $($ownershipRemoval.Count) ownership)."
}
Write-Output 'PASS: MSI contains the Application-owned DesktopFolder Mosaic shortcut, INSTALLFOLDER working directory, and an uninstall-only RemoveStartupRegistration custom action; RemoveRegistry carries no startup cleanup.'
