param([Parameter(Mandatory = $true)][string]$PackagePath)
$ErrorActionPreference = 'Stop'
$resolvedPackage = (Resolve-Path -LiteralPath $PackagePath).Path
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($resolvedPackage, 0)

function Read-Shortcuts {
    $view = $database.OpenView("SELECT Shortcut,Directory_,Name,Component_,Target,WkDir FROM Shortcut")
    try {
        $null = $view.Execute()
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
        $null = $view.Close()
    }
}

function Read-FeatureComponents {
    $view = $database.OpenView("SELECT Feature_,Component_ FROM FeatureComponents")
    try {
        $null = $view.Execute()
        while ($record = $view.Fetch()) {
            [pscustomobject]@{ Feature = $record.StringData(1); Component = $record.StringData(2) }
        }
    }
    finally {
        $null = $view.Close()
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
        $null = $view.Execute()
        while ($record = $view.Fetch()) { $rows += (& $mapper $record) }
        return $rows
    }
    finally {
        $null = $view.Close()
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
if (($cleanupAction[0].Type -band 0x401) -ne 0x401) { throw "RemoveStartupRegistration must be a deferred in-script DLL action (type bits 0x401), found $($cleanupAction[0].Type)." }
# Return="check" 会在动作返回 ERROR_INSTALL_FAILURE 时中断卸载（msiexec /x 1603、产品残留且无法再次卸载）。
# msidbCustomActionTypeContinue (0x40) 表示 Return="ignore"；这里只接受不阻断卸载的返回语义。
if (($cleanupAction[0].Type -band 0x40) -eq 0) { throw "RemoveStartupRegistration Type=$($cleanupAction[0].Type) blocks uninstall on failure; expected msidbCustomActionTypeContinue (Return=""ignore"")." }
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

# 归属键 StartupCleanup 只能写安装标记 Software\Mosaic\Installer\StartupCleanup；
# 安装事务不得触碰登录启动项或归属值（否则重装/升级会写回 DataRoot，覆盖自定义数据根）。
$registryRows = @(Read-Table "SELECT ``Registry``,Root,``Key``,Name,Component_ FROM Registry" {
    param($record)
    [pscustomobject]@{
        Registry = $record.StringData(1)
        Root = $record.IntegerData(2)
        Key = $record.StringData(3)
        Name = $record.StringData(4)
        Component = $record.StringData(5)
    }
})
$cleanupRows = @($registryRows | Where-Object { $_.Component -eq 'StartupCleanup' })
if ($cleanupRows.Count -ne 1) { throw "StartupCleanup component must own exactly one Registry row, found $($cleanupRows.Count)." }
if ($cleanupRows[0].Key -ne 'Software\Mosaic\Installer' -or $cleanupRows[0].Name -ne 'StartupCleanup') {
    throw "StartupCleanup Registry row must be Software\Mosaic\Installer\StartupCleanup, found '$($cleanupRows[0].Key)' / '$($cleanupRows[0].Name)'."
}
$startupWrites = @($registryRows | Where-Object {
    $_.Key -like 'Software\Mosaic\Startup*' -or $_.Key -eq 'Software\Microsoft\Windows\CurrentVersion\Run'
})
if ($startupWrites.Count -ne 0) {
    throw "Registry table must not write login startup or ownership values (found $($startupWrites.Count) rows: $(($startupWrites | ForEach-Object { $_.Key + '\' + $_.Name }) -join ', '))."
}
Write-Output "PASS: MSI contains the Application-owned DesktopFolder Mosaic shortcut, INSTALLFOLDER working directory, an uninstall-only non-blocking RemoveStartupRegistration custom action; startup ownership keys are not written by the installer ($($registryRows.Count) Registry rows checked)."
