param(
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [string]$ExpectedVersion = '0.17.5',
    [switch]$SkipPayloadHash,
    # 实机验收：安装/卸载到临时目录。-Live 需要一台可安装变体包的隔离机器（见文末说明）。
    [switch]$Live,
    [string]$EvidenceDir = ''
)
$ErrorActionPreference = 'Stop'
$resolvedPackage = (Resolve-Path -LiteralPath $PackagePath).Path

# 使用 WiX SDK 自带的 DTF 包装库读取 MSI 数据库与二进制流；它随构建工具一起安装。
$sdkRoot = Join-Path $env:USERPROFILE '.nuget/packages/wixtoolset.sdk'
if (-not (Test-Path -LiteralPath $sdkRoot)) { throw "WiX SDK NuGet package not found: $sdkRoot" }
$dtfPath = Get-ChildItem -LiteralPath $sdkRoot -Directory | Sort-Object Name -Descending |
    ForEach-Object { Join-Path $_.FullName 'tools/net472/WixToolset.Dtf.WindowsInstaller.dll' } |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $dtfPath) { throw 'WixToolset.Dtf.WindowsInstaller.dll not found in the WiX SDK package.' }
Add-Type -Path $dtfPath

function Fail([string]$Message) { throw "Static MSI check failed: $Message" }

function Read-MsiRows($Database, [string]$Sql, [int]$FieldCount) {
    $view = $Database.OpenView($Sql)
    try {
        $view.Execute()
        $rows = @()
        while ($true) {
            $record = $view.Fetch()
            if ($null -eq $record) { break }
            $values = @()
            for ($index = 1; $index -le $FieldCount; $index++) {
                $value = ''
                try { $value = $record.GetString($index) }
                catch { try { $value = [string]$record.GetInteger($index) } catch { $value = '' } }
                $values += $value
            }
            $rows += , $values
        }
        return ,$rows
    }
    finally { $view.Close() }
}

function Find-Row($Rows, [string]$Key, [string]$Message) {
    $found = @($Rows | Where-Object { $_[0] -ceq $Key })
    if ($found.Count -ne 1) { Fail "$Message (found $($found.Count) rows for '$Key')." }
    return $found[0]
}

$database = New-Object WixToolset.Dtf.WindowsInstaller.Database($resolvedPackage)
$temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) ('mosaic-msi-check-' + [guid]::NewGuid().ToString('N'))
try {
    # 产品标识与版本必须与发布版本一致。
    $properties = @{}
    $propertyRows = Read-MsiRows $database 'SELECT * FROM Property' 2
    foreach ($row in $propertyRows) { $properties[$row[0]] = $row[1] }
    if ($properties['ProductVersion'] -cne $ExpectedVersion) { Fail "ProductVersion is '$($properties['ProductVersion'])', expected '$ExpectedVersion'." }
    if ($properties['UpgradeCode'] -cne '{4D2B073C-72D5-4C3A-B845-65FC2C52D23C}') { Fail "UpgradeCode is '$($properties['UpgradeCode'])'." }
    # 不设置 ErrorDialog：引擎错误由系统消息框显示真实错误码；FatalError 只作收尾页面。
    # 指定 ErrorDialog 时 MSI 只创建当前消息需要的 Error 按钮，ErrorText 的
    # Control_Next 指向未创建的 ErrorYes，真实错误会被 2814 掩盖。
    if ($properties.ContainsKey('ErrorDialog')) { Fail "ErrorDialog must not be set (found '$($properties['ErrorDialog'])')." }
    if ($properties['DefaultUIFont'] -cne 'MosaicFont') { Fail "DefaultUIFont is '$($properties['DefaultUIFont'])'." }

    # 扫描、路径校验与复检必须全部来自包内原生动作 DLL，不能依赖安装目录。
    $expectedActions = @(
        'DetectInstallState', 'ScanPayload', 'EnforceInstallFolder', 'ValidateInstallFolder',
        'RestoreDefaultInstallFolder', 'BrowseInstallFolder', 'PrefillInstallPath',
        'ApplyRepairRequest', 'CloseRunningApp', 'VerifyRepairedPayload')
    $customActions = @{}
    $customActionRows = Read-MsiRows $database 'SELECT * FROM CustomAction' 4
    foreach ($row in $customActionRows) { $customActions[$row[0]] = $row }
    foreach ($name in $expectedActions) {
        if (-not $customActions.ContainsKey($name)) { Fail "CustomAction '$name' is missing." }
        $action = $customActions[$name]
        # Type 1（DLL 动作）+ 64（Return="ignore" 的 msidbCustomActionTypeContinue）合法，
        # 如 CloseRunningApp；按位检查类型位而不是严格等于 1。
        if ((([int]$action[1] -band 1) -eq 0) -or $action[2] -cne 'MosaicActions' -or $action[3] -cne $name) {
            Fail "CustomAction '$name' must be type 1 from Binary 'MosaicActions' targeting '$name'."
        }
    }
    if (-not $customActions.ContainsKey('SetArpInstallLocation')) { Fail 'SetArpInstallLocation custom action is missing.' }
    $arpAction = $customActions['SetArpInstallLocation']
    if ($arpAction[1] -ne '51' -or $arpAction[2] -cne 'ARPINSTALLLOCATION' -or $arpAction[3] -cne '[INSTALLFOLDER]') {
        Fail 'SetArpInstallLocation must be a type 51 action setting ARPINSTALLLOCATION to [INSTALLFOLDER].'
    }
    foreach ($binary in @('MosaicActions', 'MosaicPayloadManifest')) {
        # 只查名称列：提前读取 Binary 的 Data 流会让后续 GetStream 得到空值。
        $binaryRows = Read-MsiRows $database "SELECT Name FROM Binary WHERE Name='$binary'" 1
        if ($binaryRows.Count -ne 1) { Fail "Binary '$binary' is missing." }
    }
    # 扫描/复检失败必须传播为真实失败，重启安排必须单独归类；这些是行为契约的源码级回归，
    # 防止又退回「只设置提示属性、/qn 仍返回 0」。
    $actionsSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'installer/actions/MosaicInstallerActions.cpp') -Raw
    foreach ($needle in @('INSTALLMESSAGE_ERROR', 'IsRebootPending', 'MSIRUNMODE_REBOOTATEND', 'MOSAICMAINTBUTTONTEXT', 'PendingReboot')) {
        if ($actionsSource -notlike "*$needle*") { Fail "Native actions must implement '$needle'." }
    }
    if ([regex]::Matches($actionsSource, 'return ERROR_INSTALL_FAILURE').Count -lt 2) {
        Fail 'ScanPayload and VerifyRepairedPayload must both return ERROR_INSTALL_FAILURE on failure.'
    }
    # 卸载必须恢复产品登记的位置，否则自定义安装目录的文件不会被移除（0.17.4 实机缺陷）。
    if ($actionsSource -notlike '*RestoreInstallFolderForRemoval*' -or $actionsSource -notlike '*INSTALLPROPERTY_INSTALLLOCATION*') {
        Fail 'Uninstall must restore INSTALLFOLDER from the registered product location.'
    }
    # 维护自动修复改为在线执行：包内固定 DISABLEROLLBACK=1，引擎不再在目标卷根目录
    # 的 Config.Msi 生成 .rbf 回滚备份（仅 SYSTEM/Admin 可写），per-user 安装位于
    # 非系统驱动器时用户上下文也不会因「设置备份文件安全」报错误 5。代价是安装失败
    # 时没有引擎级自动回滚，需重新运行安装包。
    if ($properties['DISABLEROLLBACK'] -cne '1') {
        Fail "DISABLEROLLBACK must be 1 (found '$($properties['DISABLEROLLBACK'])') so the engine never creates Config.Msi rollback backups on non-system drives."
    }
    # 扫描发现缺失/损坏后由 ApplyRepairRequest 在执行序列设置 REINSTALL=ALL，
    # 显式 /f 优先；REINSTALLMODE 只在为空时补 amus。
    if ($actionsSource -notlike '*SetProperty(hInstall, L"REINSTALL", L"ALL");*') {
        Fail 'Maintenance auto-repair must set REINSTALL=ALL from ApplyRepairRequest.'
    }
    if ($actionsSource -notlike '*REINSTALLMODE", L"amus"*') {
        Fail 'ApplyRepairRequest must default REINSTALLMODE to amus when the caller did not specify it.'
    }
    if ($actionsSource -notlike '*MOSAICREPAIRAUTOMATIC*') {
        Fail 'ScanPayload must mark MOSAICREPAIRAUTOMATIC when the payload needs repair.'
    }
    # 自动关闭正在运行的 Mosaic：按安装位置枚举进程、先 WM_CLOSE 再强制结束。
    foreach ($needle in @('CreateToolhelp32Snapshot', 'QueryFullProcessImageNameW', 'TerminateProcess', 'CloseRunningApp')) {
        if ($actionsSource -notlike "*$needle*") { Fail "CloseRunningApp must implement '$needle'." }
    }
    # 扫描动作借用 Binary 表读取清单，必须关闭 MsiGetActiveDatabase 返回的数据库句柄。
    if ($actionsSource -notlike '*MsiCloseHandle(database)*') {
        Fail 'ReadBinaryStream must close the active database handle.'
    }

    # 执行序列：状态检测早于成本计算，扫描在成本计算前运行，复检在提交之后。
    # 维护自动修复由 ApplyRepairRequest 在 CostFinalize 之前设置 REINSTALL=ALL。
    $executeSequence = Read-MsiRows $database 'SELECT * FROM InstallExecuteSequence' 3
    $detect = Find-Row $executeSequence 'DetectInstallState' 'InstallExecuteSequence entry'
    if ($detect[2] -ne '26' -or $detect[1] -notlike '*NOT REMOVE*') { Fail "DetectInstallState must run at 26 with 'NOT REMOVE'." }
    $restore = Find-Row $executeSequence 'RestoreInstallFolderForRemoval' 'InstallExecuteSequence entry'
    if ($restore[2] -ne '27' -or $restore[1] -notlike '*REMOVE*') {
        Fail 'Uninstall must restore the registered install folder at 27 before CostFinalize.'
    }
    $enforce = Find-Row $executeSequence 'EnforceInstallFolder' 'InstallExecuteSequence entry'
    if ($enforce[2] -ne '950' -or $enforce[1] -notlike '*NOT Installed*') { Fail 'EnforceInstallFolder must run at 950 only for new installs.' }
    $scan = Find-Row $executeSequence 'ScanPayload' 'InstallExecuteSequence entry'
    if ($scan[2] -ne '990' -or $scan[1] -notlike '*MOSAICSTATE*Maintenance*' -or $scan[1] -notlike '*NOT REMOVE*') {
        Fail 'ScanPayload must run at 990 for maintenance only and never on uninstall.'
    }
    if ($scan[1] -notlike '*NOT MOSAICSCANSTATUS*') {
        Fail 'Silent maintenance must scan in the execute sequence, while UI scans reuse their result.'
    }
    $verify = Find-Row $executeSequence 'VerifyRepairedPayload' 'InstallExecuteSequence entry'
    # 复检只在实际修复后运行：MOSAICREPAIRNEEDED 不能单独触发（维护检测到缺失/
    # 损坏但用户未点修复时，复检会误报「修复后复检仍未通过」）。
    if ($verify[2] -ne '6700' -or $verify[1] -notlike '*NOT REMOVE AND REINSTALL*' -or $verify[1] -like '*MOSAICREPAIRNEEDED*') {
        Fail 'VerifyRepairedPayload must run at 6700 after the transaction and only when REINSTALL is set.'
    }
    $arp = Find-Row $executeSequence 'SetArpInstallLocation' 'InstallExecuteSequence entry'
    if ([int]$arp[2] -le 1000 -or $arp[1] -notlike '*MOSAICLOCATIONINHERITED*') {
        Fail 'SetArpInstallLocation must run after CostFinalize and also for confirmed inherited maintenance locations.'
    }
    # 维护自动修复：ApplyRepairRequest 必须在 CostFinalize 之前把扫描结果落成 REINSTALL。
    $repairRequest = Find-Row $executeSequence 'ApplyRepairRequest' 'InstallExecuteSequence entry'
    $costFinalizeRow = Find-Row $executeSequence 'CostFinalize' 'InstallExecuteSequence entry'
    if ([int]$repairRequest[2] -ge [int]$costFinalizeRow[2] -or $repairRequest[1] -notlike '*NOT REMOVE*') {
        Fail 'ApplyRepairRequest must run before CostFinalize and never on uninstall.'
    }
    if ([int]$repairRequest[2] -le [int]$scan[2]) {
        Fail 'ApplyRepairRequest must run after ScanPayload so the repair marker is already set.'
    }
    # 自动关闭应用必须在 CostFinalize（INSTALLFOLDER 已解析）之后、InstallValidate 之前，
    # 健康维护不改文件时不关闭应用。
    $closeApp = Find-Row $executeSequence 'CloseRunningApp' 'InstallExecuteSequence entry'
    $installValidate = Find-Row $executeSequence 'InstallValidate' 'InstallExecuteSequence entry'
    if ([int]$closeApp[2] -le [int]$costFinalizeRow[2] -or [int]$closeApp[2] -ge [int]$installValidate[2]) {
        Fail 'CloseRunningApp must run after CostFinalize and before InstallValidate.'
    }
    if ($closeApp[1] -notlike '*MOSAICSCANSTATUS*Healthy*') {
        Fail 'CloseRunningApp must skip healthy maintenance that does not touch files.'
    }

    # 界面序列：自动路由到首次安装、维护、升级或阻断页，完成页与错误页不可缺失。
    $uiSequence = Read-MsiRows $database 'SELECT * FROM InstallUISequence' 3
    $expectedUi = @{
        FatalError = -3; UserExit = -2; FindRelatedProducts = 25; DetectInstallState = 30
        FreshStartDlg = 1001; ScanPayload = 1002; MaintenanceDlg = 1003; UpgradeDlg = 1004
        BlockedDlg = 1005; UnknownDlg = 1006; ProgressDlg = 1290
        VerifyRepairedPayload = 1301; Exit = 1303
    }
    foreach ($name in $expectedUi.Keys) {
        $sequence = $expectedUi[$name]
        if (@($uiSequence | Where-Object { $_[0] -ceq $name -and [int]$_[2] -eq $sequence }).Count -eq 0) {
            Fail "InstallUISequence must contain '$name' at $sequence."
        }
    }
    # 再次双击同版本 MSI 必须先自动扫描；健康结果才显示维护页，且显式 /f 不被健康页截断。
    $uiScan = Find-Row $uiSequence 'ScanPayload' 'InstallUISequence entry'
    if ($uiScan[1] -notlike '*MOSAICSTATE*Maintenance*' -or $uiScan[1] -notlike '*NOT REMOVE*') {
        Fail 'InstallUISequence ScanPayload must run automatically for maintenance only.'
    }
    $uiMaintenanceShow = @($uiSequence | Where-Object { $_[0] -ceq 'MaintenanceDlg' })
    if ($uiMaintenanceShow.Count -ne 1 -or $uiMaintenanceShow[0][1] -notlike '*MOSAICSCANSTATUS*Healthy*' -or $uiMaintenanceShow[0][1] -notlike '*NOT REINSTALL*') {
        Fail 'MaintenanceDlg must only be shown for a healthy scan without an explicit /f repair.'
    }
    $adminUi = Read-MsiRows $database 'SELECT * FROM AdminUISequence' 3
    if (@($adminUi | Where-Object { $_[0] -ceq 'Exit' -and [int]$_[2] -eq 1301 }).Count -eq 0) {
        Fail "AdminUISequence must show 'Exit' at 1301."
    }

    # FatalError 只是安装失败后的收尾页，首个可聚焦控件是关闭按钮。
    $dialogs = Read-MsiRows $database 'SELECT * FROM Dialog' 10
    $fatal = Find-Row $dialogs 'FatalError' 'Dialog entry'
    if ($fatal[7] -cne 'Close') {
        Fail 'FatalError must focus its Close button first.'
    }
    $filesInUse = Find-Row $dialogs 'FilesInUse' 'Dialog entry'
    if ($filesInUse[7] -cne 'FileList') { Fail 'FilesInUse must focus its process list first.' }
    $exit = Find-Row $dialogs 'Exit' 'Dialog entry'
    if ($exit[7] -cne 'Finish') { Fail 'Exit must focus its Finish button first.' }

    # FatalError 是普通收尾页，不得带错误对话框样式（否则可能被当作 ErrorDialog 校验）。
    $controls = Read-MsiRows $database 'SELECT * FROM Control' 12
    if (([int]$fatal[5] -band 0x10000) -ne 0) {
        Fail 'FatalError must not carry the error-dialog style bit.'
    }
    if (@($controls | Where-Object { $_[0] -ceq 'FatalError' -and $_[1] -ceq 'Close' -and $_[2] -ceq 'PushButton' }).Count -eq 0) {
        Fail 'FatalError must offer a Close button.'
    }
    $listBox = @($controls | Where-Object { $_[0] -ceq 'FilesInUse' -and $_[2] -ceq 'ListBox' })
    if ($listBox.Count -ne 1 -or $listBox[0][8] -cne 'FileInUseProcess') { Fail 'FilesInUse must contain a ListBox bound to FileInUseProcess.' }

    # 安装位置控件与按钮事件：浏览、恢复默认、校验后再确认。
    $pathEdit = @($controls | Where-Object { $_[0] -ceq 'LocationDlg' -and $_[2] -ceq 'PathEdit' })
    if ($pathEdit.Count -ne 1 -or $pathEdit[0][8] -cne 'MOSAICINSTALLPATH') { Fail 'LocationDlg must edit MOSAICINSTALLPATH.' }
    $events = Read-MsiRows $database 'SELECT * FROM ControlEvent' 6
    if (@($events | Where-Object { $_[0] -ceq 'LocationDlg' -and $_[2] -ceq 'DoAction' -and $_[3] -ceq 'ValidateInstallFolder' }).Count -eq 0) {
        Fail 'LocationDlg must validate the path before continuing.'
    }
    if (@($events | Where-Object { $_[0] -ceq 'LocationDlg' -and $_[2] -ceq 'NewDialog' -and $_[3] -ceq 'ConfirmDlg' }).Count -eq 0) {
        Fail 'LocationDlg must continue to ConfirmDlg.'
    }
    # 2856 回归：Browse/Restore 不得用 NewDialog 回到 LocationDlg（PathEdit 属性一旦有
    # 变更通知，MSI 视对话框为仍被引用并拒绝销毁，NewDialog 回自身报 2856 并中断安装），
    # 必须改用 SetProperty 控制事件把新值推回 PathEdit。生成的 ControlEvent 行 Event
    # 列填 "[MOSAICINSTALLPATH]"（SetProperty 控制事件以 Event 列的 [属性名] 表示，
    # 并非空字符串），Argument 为 "[MOSAICINSTALLPATH]"。
    foreach ($button in 'Browse', 'Restore') {
        if (@($events | Where-Object { $_[0] -ceq 'LocationDlg' -and $_[1] -ceq $button -and $_[2] -ceq 'NewDialog' -and $_[3] -ceq 'LocationDlg' }).Count -ne 0) {
            Fail "LocationDlg $button must not NewDialog back to LocationDlg (causes error 2856); use a SetProperty event instead."
        }
        if (@($events | Where-Object { $_[0] -ceq 'LocationDlg' -and $_[1] -ceq $button -and $_[2] -ceq '[MOSAICINSTALLPATH]' -and $_[3] -ceq '[MOSAICINSTALLPATH]' }).Count -eq 0) {
            Fail "LocationDlg $button must publish SetProperty MOSAICINSTALLPATH (Event column '[MOSAICINSTALLPATH]') to refresh the PathEdit."
        }
    }
    if (@($dialogs | Where-Object { $_[0] -ceq 'MaintStartDlg' }).Count -ne 0) {
        Fail 'Maintenance must not wait behind an extra MaintStartDlg page.'
    }
    # 健康维护在扫描健康时提前结束 UI（不进入写文件的执行阶段）；结束动作必须是
    # EndDialog Return，Exit 参数代表用户取消（1602），会让 msiexec 误报取消。
    $healthyExit = @($events | Where-Object { $_[0] -ceq 'MaintenanceDlg' -and $_[1] -ceq 'Next' -and $_[2] -ceq 'EndDialog' -and $_[3] -ceq 'Return' -and $_[4] -like '*MOSAICSCANSTATUS*Healthy*' -and $_[4] -like '*NOT REINSTALL*' })
    if ($healthyExit.Count -ne 1) {
        Fail 'Healthy maintenance must end the UI with EndDialog Return before the file-writing execution phase.'
    }
    # 第二个 Return 事件的条件是 MOSAICSCANSTATUS <> "Healthy" OR REINSTALL（区分健康
    # 提前结束：健康条件的 NOT REINSTALL 同样包含子串 REINSTALL，需用 <> 锚定）。
    $repairContinue = @($events | Where-Object { $_[0] -ceq 'MaintenanceDlg' -and $_[1] -ceq 'Next' -and $_[2] -ceq 'EndDialog' -and $_[3] -ceq 'Return' -and $_[4] -like '*Healthy*" OR REINSTALL*' })
    if ($repairContinue.Count -ne 1) {
        Fail 'Maintenance must continue to MSI repair when files are missing/damaged or /f was explicit.'
    }
    if ($healthyExit[0][4] -ceq $repairContinue[0][4]) {
        Fail 'Healthy early-exit and repair continuation must use distinct conditions.'
    }
    if (@($events | Where-Object { $_[0] -ceq 'MaintenanceDlg' -and $_[2] -ceq 'DoAction' -and $_[3] -ceq 'ScanPayload' }).Count -eq 0) {
        Fail 'MaintenanceDlg must allow re-scanning without leaving the page.'
    }
    $scanSummary = @($controls | Where-Object { $_[0] -ceq 'ProgressDlg' -and $_[1] -ceq 'ScanSummary' -and $_[9] -like '*MOSAICSCANSUMMARY*' })
    if ($scanSummary.Count -ne 1) { Fail 'Automatic repair must show the scan summary on the progress page.' }

    # 进度页必须非模态且可见：模态页会阻塞 UI 序列，ExecuteAction 永远不被执行，安装停在空白进度页。
    $progress = Find-Row $dialogs 'ProgressDlg' 'Dialog entry'
    $progressAttributes = [int]$progress[5]
    if (($progressAttributes -band 2) -ne 0) {
        Fail 'ProgressDlg must be modeless (Dialog.Attributes must not contain msidbDialogAttributesModal=2); a modal progress page blocks ExecuteAction forever.'
    }
    if (($progressAttributes -band 1) -eq 0) {
        Fail 'ProgressDlg must remain visible (msidbDialogAttributesVisible=1).'
    }
    $executeAction = @($uiSequence | Where-Object { $_[0] -ceq 'ExecuteAction' })
    $progressShow = @($uiSequence | Where-Object { $_[0] -ceq 'ProgressDlg' })
    if ($executeAction.Count -ne 1 -or $progressShow.Count -ne 1 -or [int]$progressShow[0][2] -ge [int]$executeAction[0][2]) {
        Fail 'InstallUISequence must show ProgressDlg before an existing ExecuteAction.'
    }
    # 引擎事件订阅：ActionText 更新当前操作文字，SetProgress 驱动进度条。
    $actionTextControl = @($controls | Where-Object { $_[0] -ceq 'ProgressDlg' -and $_[1] -ceq 'ActionText' })
    if ($actionTextControl.Count -ne 1 -or $actionTextControl[0][9] -like '*[[]ActionText[]]*') {
        Fail 'ProgressDlg ActionText must subscribe to the engine event instead of reading a static [ActionText] property.'
    }
    $eventMappings = Read-MsiRows $database 'SELECT * FROM EventMapping' 4
    foreach ($mapping in @(@('ActionText', 'ActionText', 'Text'), @('ProgressBar', 'SetProgress', 'Progress'))) {
        $control = $mapping[0]; $event = $mapping[1]; $attribute = $mapping[2]
        if (@($eventMappings | Where-Object { $_[0] -ceq 'ProgressDlg' -and $_[1] -ceq $control -and $_[2] -ceq $event -and $_[3] -ceq $attribute }).Count -ne 1) {
            Fail "EventMapping must subscribe ProgressDlg.$control to $event/$attribute."
        }
    }
    # 取消必须确认，并通知安装引擎取消；非模态进度页不能直接 EndDialog 跳过确认。
    if (@($dialogs | Where-Object { $_[0] -ceq 'CancelDlg' }).Count -ne 1) { Fail 'CancelDlg must exist for progress-page cancellation confirmation.' }
    if (@($events | Where-Object { $_[0] -ceq 'ProgressDlg' -and $_[1] -ceq 'Cancel' -and $_[2] -ceq 'SpawnDialog' -and $_[3] -ceq 'CancelDlg' }).Count -ne 1) {
        Fail 'ProgressDlg Cancel must spawn CancelDlg for confirmation.'
    }
    if (@($events | Where-Object { $_[0] -ceq 'CancelDlg' -and $_[1] -ceq 'Yes' -and $_[2] -ceq 'EndDialog' -and $_[3] -ceq 'Exit' }).Count -ne 1) {
        Fail 'CancelDlg Yes must end the UI sequence so the engine cancels and rolls back.'
    }
    if (@($events | Where-Object { $_[0] -ceq 'CancelDlg' -and $_[1] -ceq 'No' -and $_[2] -ceq 'EndDialog' -and $_[3] -ceq 'Return' }).Count -ne 1) {
        Fail 'CancelDlg No must return to the progress page and continue installing.'
    }

    # 成功收尾与提前结束必须是 EndDialog Return：Exit 参数代表用户取消（1602），
    # 会让成功安装显示「安装已取消」并返回错误退出码。
    if (@($events | Where-Object { $_[0] -ceq 'Exit' -and $_[1] -ceq 'Finish' -and $_[2] -ceq 'EndDialog' -and $_[3] -ceq 'Return' }).Count -ne 1) {
        Fail 'Exit Finish must end with EndDialog Return; the Exit argument reports a user cancellation (1602).'
    }
    $healthyEnd = @($events | Where-Object { $_[0] -ceq 'MaintenanceDlg' -and $_[1] -ceq 'Next' -and $_[2] -ceq 'EndDialog' })
    if (@($healthyEnd | Where-Object { $_[3] -ceq 'Exit' }).Count -ne 0) {
        Fail 'MaintenanceDlg must not use EndDialog Exit; healthy early exit must be Return so msiexec returns success.'
    }

    # 子目录解析：每个载荷子目录必须有执行序列的 Type-51 动作，在 CostFinalize 之前
    # （ICE12 要求）且在 EnforceInstallFolder(950) 之后按当前 INSTALLFOLDER 重设目标，
    # 否则 UI 自定义路径安装时语言资源文件会落进默认目录（UI 序列 CostFinalize 先于
    # 路径校验解析了默认值，执行序列不会重算已存在的目录属性）。
    $directoryTable = Read-MsiRows $database 'SELECT * FROM Directory' 3
    $payloadDirs = @($directoryTable | Where-Object { $_[1] -ceq 'INSTALLFOLDER' })
    if ($payloadDirs.Count -eq 0) { Fail 'Directory table must contain payload subdirectories under INSTALLFOLDER.' }
    $customActions = Read-MsiRows $database 'SELECT * FROM CustomAction' 4
    $execSequence = Read-MsiRows $database 'SELECT * FROM InstallExecuteSequence' 4
    $costFinalize = @($execSequence | Where-Object { $_[0] -ceq 'CostFinalize' })
    $enforce = @($execSequence | Where-Object { $_[0] -ceq 'EnforceInstallFolder' })
    if ($costFinalize.Count -ne 1 -or $enforce.Count -ne 1) { Fail 'InstallExecuteSequence must contain EnforceInstallFolder and CostFinalize.' }
    foreach ($dirRow in $payloadDirs) {
        $dirId = $dirRow[0]
        if ($dirId -ceq 'INSTALLFOLDER') { continue }
        $actionId = 'SetDir' + $dirId
        $ca = @($customActions | Where-Object { $_[0] -ceq $actionId })
        if ($ca.Count -ne 1 -or $ca[0][1] -ne '51' -or $ca[0][2] -ne $dirId) {
            Fail "Subdirectory '$dirId' must have a Type-51 custom action (SetDir$dirId) targeting itself."
        }
        $seq = @($execSequence | Where-Object { $_[0] -ceq $actionId })
        if ($seq.Count -ne 1) { Fail "InstallExecuteSequence must schedule $actionId." }
        $seqNo = [int]$seq[0][2]
        if ($seqNo -ge [int]$costFinalize[0][2]) {
            Fail "$actionId must run before CostFinalize (ICE12: a Type-51 targeting a directory cannot follow it)."
        }
        if ($seqNo -le [int]$enforce[0][2]) {
            Fail "$actionId must run after EnforceInstallFolder so [INSTALLFOLDER] already holds the final path."
        }
    }
    $exitTitle = @($controls | Where-Object { $_[0] -ceq 'Exit' -and $_[1] -ceq 'Title' -and $_[9] -like '*MOSAICEXITTITLE*' })
    if ($exitTitle.Count -ne 1) { Fail 'Exit must show a result title that distinguishes success from reboot-pending.' }
    $styles = Read-MsiRows $database 'SELECT * FROM TextStyle' 5
    if (@($styles | Where-Object { $_[0] -ceq 'MosaicFont' }).Count -eq 0) { Fail 'TextStyle MosaicFont is missing.' }

    # 阻断条件与安装位置登记。
    $launch = Read-MsiRows $database 'SELECT * FROM LaunchCondition' 2
    if (@($launch | Where-Object { $_[0] -ceq 'NOT MOSAICBLOCKED' }).Count -eq 0) { Fail 'LaunchCondition must stop identity conflicts.' }
    $registry = Read-MsiRows $database 'SELECT * FROM Registry' 6
    $installLocation = @($registry | Where-Object { $_[2] -ceq 'Software\Mosaic\Installer' -and $_[3] -ceq 'InstallLocation' })
    if ($installLocation.Count -ne 1 -or $installLocation[0][4] -cne '[INSTALLFOLDER]' -or $installLocation[0][5] -cne 'InstallPathMetadata') {
        Fail 'InstallPathMetadata must record InstallLocation under HKCU Software\Mosaic\Installer.'
    }

    # 载荷清单：以包内清单为准，逐项与 File 表核对；同名大小篡改也会被 SHA-256 捕获。
    $manifestView = $database.OpenView("SELECT Data FROM Binary WHERE Name='MosaicPayloadManifest'")
    $manifestPath = Join-Path $temporaryRoot 'Manifest.tsv'
    try {
        $manifestView.Execute()
        $record = $manifestView.Fetch()
        if ($null -eq $record) { Fail 'Payload manifest stream is empty.' }
        New-Item -ItemType Directory -Force $temporaryRoot | Out-Null
        $stream = $record.GetStream(1)
        if ($null -eq $stream) { Fail 'Payload manifest stream could not be opened.' }
        $fileStream = [IO.File]::Create($manifestPath)
        try { $stream.CopyTo($fileStream) } finally { $fileStream.Close(); $stream.Dispose() }
    }
    finally { $manifestView.Close() }
    $manifestLines = [IO.File]::ReadAllLines($manifestPath)
    if ($manifestLines.Count -lt 2 -or $manifestLines[0] -cne 'mosaic-manifest-v1') { Fail 'Payload manifest header is invalid.' }
    $fileRows = @{}
    $fileView = $database.OpenView('SELECT File, FileSize, Component_ FROM File')
    try {
        $fileView.Execute()
        while ($true) {
            $record = $fileView.Fetch()
            if ($null -eq $record) { break }
            $fileRows[$record.GetString(1)] = @{ Size = [int64]$record.GetInteger(2); Component = $record.GetString(3) }
        }
    }
    finally { $fileView.Close() }
    $manifestFiles = @()
    $manifestShortcuts = @()
    foreach ($line in $manifestLines) {
        if ($line -like 'file*') {
            $parts = $line -split "`t"
            if ($parts.Count -ne 6) { Fail "Malformed manifest file row: $line" }
            $manifestFiles += , $parts
            if (-not $fileRows.ContainsKey($parts[5])) { Fail "Manifest file '$($parts[1])' is not in the File table." }
            if ([int64]$parts[2] -ne $fileRows[$parts[5]].Size) { Fail "Manifest size mismatch for '$($parts[1])'." }
            if ($parts[4] -cne $fileRows[$parts[5]].Component) { Fail "Manifest component mismatch for '$($parts[1])'." }
        }
        elseif ($line -like 'shortcut*') {
            $parts = $line -split "`t"
            if ($parts.Count -ne 4) { Fail "Malformed manifest shortcut row: $line" }
            $manifestShortcuts += , $parts
        }
    }
    if ($manifestFiles.Count -ne $fileRows.Count) { Fail "Manifest lists $($manifestFiles.Count) files but the File table has $($fileRows.Count)." }
    if ($manifestShortcuts.Count -ne 2) { Fail "Manifest must describe the desktop and start menu shortcuts (found $($manifestShortcuts.Count))." }
    $shortcutRows = Read-MsiRows $database 'SELECT * FROM Shortcut' 6
    foreach ($expected in @(@('desktop', 'DesktopFolder'), @('programmenu', 'MosaicMenu'))) {
        $manifestShortcut = @($manifestShortcuts | Where-Object { $_[1] -ceq $expected[0] })
        if ($manifestShortcut.Count -ne 1) { Fail "Manifest is missing the '$($expected[0])' shortcut row." }
        $linkName = [IO.Path]::GetFileNameWithoutExtension($manifestShortcut[0][2])
        $row = @($shortcutRows | Where-Object { $_[1] -ceq $expected[1] -and $_[2] -ceq $linkName })
        if ($row.Count -ne 1 -or $row[0][4] -cne '[INSTALLFOLDER]Mosaic.Desktop.exe') {
            Fail "Shortcut '$($expected[0])' must target [INSTALLFOLDER]Mosaic.Desktop.exe."
        }
        # 清单里的 relativeLink 是相对“标准文件夹”（桌面/开始菜单程序）的完整路径；
        # 原生复检动作直接拼 folder + relativeLink，因此这里必须与 Shortcut 行的目录链一致，
        # 否则会在开始菜单下多叠一层 Mosaic，修复后复检永远判缺失（0.19.18 的实际故障）。
        $dirRowsForShortcut = Read-MsiRows $database 'SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`' 3
        $dirByName = @{}
        foreach ($d in $dirRowsForShortcut) { $dirByName[$d[0]] = $d }
        $segments = @()
        $cursor = $row[0][1]
        while ($cursor -and $cursor -notin @('DesktopFolder', 'ProgramMenuFolder', 'TARGETDIR') -and $dirByName.ContainsKey($cursor)) {
            $seg = ($dirByName[$cursor][2] -split '\|')[-1] -replace '\.$',''
            if ($seg -and $seg -ne '.') { $segments = @($seg) + $segments }
            $cursor = $dirByName[$cursor][1]
        }
        $linkFile = ($manifestShortcut[0][2] -split '\\' | Select-Object -Last 1)
        $expectedRelative = (@($segments) + @($linkFile)) -join '\'
        if ($manifestShortcut[0][2] -cne $expectedRelative) {
            Fail "Manifest relativeLink '$($manifestShortcut[0][2])' must equal '$expectedRelative' derived from the Shortcut directory chain."
        }
    }

    # 媒体与载荷桶：单个内嵌 CAB，顺序覆盖全部文件。
    $media = Read-MsiRows $database 'SELECT * FROM Media' 4
    if ($media.Count -ne 1 -or [int]$media[0][1] -ne $fileRows.Count) { Fail "Media table must contain one cabinet covering all $($fileRows.Count) files." }
    $streams = Read-MsiRows $database 'SELECT Name FROM _Streams' 1
    if (@($streams | Where-Object { $_[0] -like '*.cab' }).Count -eq 0) { Fail 'Embedded cabinet stream is missing.' }

    if (-not $SkipPayloadHash) {
        # 逐文件解包并复核 SHA-256，证明修复能从包内恢复与清单完全一致的载荷。
        $cabPath = Join-Path $temporaryRoot 'payload.cab'
        $cabView = $database.OpenView("SELECT Data FROM _Streams WHERE Name='cab1.cab'")
        try {
            $cabView.Execute()
            $record = $cabView.Fetch()
            if ($null -eq $record) { Fail 'cab1.cab stream is empty.' }
            $stream = $record.GetStream(1)
            $fileStream = [IO.File]::Create($cabPath)
            try { $stream.CopyTo($fileStream) } finally { $fileStream.Close(); $stream.Dispose() }
        }
        finally { $cabView.Close() }
        $payloadRoot = Join-Path $temporaryRoot 'payload'
        New-Item -ItemType Directory -Force $payloadRoot | Out-Null
        & (Join-Path $env:SystemRoot 'System32/expand.exe') $cabPath -F:* $payloadRoot | Out-Null
        $hashed = 0
        foreach ($parts in $manifestFiles) {
            $member = Join-Path $payloadRoot $parts[5]
            if (-not (Test-Path -LiteralPath $member)) { Fail "Cabinet member for '$($parts[1])' is missing." }
            $hash = (Get-FileHash -LiteralPath $member -Algorithm SHA256).Hash
            if ($hash -cne $parts[3]) { Fail "Cabinet payload hash mismatch for '$($parts[1])'." }
            $hashed++
        }
        Write-Output "Checked $hashed cabinet members against manifest SHA-256."
    }

    Write-Output "PASS: MSI static structure, maintenance routing, dialogs, payload manifest and cabinet integrity verified for $ExpectedVersion."
}
finally {
    $database.Dispose()
    if (Test-Path -LiteralPath $temporaryRoot) { Remove-Item -LiteralPath $temporaryRoot -Recurse -Force }
}

# ---------------------------------------------------------------------------
# 实机验收（-Live）。静态检查始终运行；下面的安装/卸载只在显式 -Live 且隔离机器上执行。
#
# 步骤覆盖：
#   1) 构建一个 UpgradeCode/Name 与正式版不同的变体包（同版本正式包会被 DetectInstallState
#      判为 BlockedSameVersion 拒绝安装）。
#   2) msiexec /i 变体包 /qn INSTALLFOLDER=<临时目录>，断言退出码 0 且主程序就位。
#   3) 启动 Mosaic.Desktop.exe --data-root <临时数据根>，进入维护页触发「保留数据」分支。
#   4) 再触发「删除数据」分支，断言临时数据根下的 mosaic.sqlite 与附件目录被删。
#   5) msiexec /x <ProductCode> /qn，断言退出码 0 且安装目录被清理。
#
# 说明：步骤 3、4 需要在交互式 WPF 维护页上点击确认，无人值守脚本无法可靠驱动，
# 因此在 -Live 下也会把这两步标记为 Skipped 并写明原因；其数据删除语义由
# tests/Mosaic.Wpf.Tests 中 Uninstall_data_targets_include_the_relocated_database_and_attachments
# 用真实临时文件断言覆盖。
if (-not $Live) {
    Write-Output 'Live acceptance skipped (pass -Live to install/uninstall the package on an isolated machine).'
    return
}

$evidenceRoot = $EvidenceDir
if ([string]::IsNullOrWhiteSpace($evidenceRoot)) {
    $evidenceRoot = Join-Path (Split-Path $PSScriptRoot -Parent) 'docs/evidence/win-maintenance'
}
New-Item -ItemType Directory -Force -Path $evidenceRoot | Out-Null
$liveLog = Join-Path $evidenceRoot ('live-acceptance-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
$steps = New-Object System.Collections.ArrayList

function Write-LiveLog([string]$message) {
    $line = ('[{0}] {1}' -f (Get-Date -Format 'o'), $message)
    Write-Output $line
    Add-Content -LiteralPath $liveLog -Value $line -Encoding UTF8
}
function Add-Step([string]$name, [string]$status, [int]$exitCode, [string]$detail) {
    [void]$steps.Add([ordered]@{ step = $name; status = $status; exitCode = $exitCode; detail = $detail })
    Write-LiveLog ('step {0}: {1} (exit={2}) {3}' -f $name, $status, $exitCode, $detail)
}

$variantRoot = Join-Path ([IO.Path]::GetTempPath()) ('mosaic-live-' + [guid]::NewGuid().ToString('N'))
$variantInstall = Join-Path $variantRoot 'install'
$variantDataRoot = Join-Path $variantRoot 'data'
$variantVersion = '0.0.1'
$variantMsi = $null
$productCode = $null
try {
    # ---- 步骤 1：构建变体包 ----
    $payloadWxs = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/installer/Payload.wxs'
    $actionsDll = Join-Path $PSScriptRoot 'installer/actions/bin/MosaicInstallerActions.dll'
    $manifest = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/installer/Manifest.tsv'
    $missing = @($payloadWxs, $actionsDll, $manifest) | Where-Object { -not (Test-Path -LiteralPath $_) }
    if ($missing.Count -gt 0) {
        Add-Step 'build-variant' 'Skipped' 0 ('缺少打包产物：' + ($missing -join '; ') + '。先运行 build/package.ps1 生成 Payload.wxs / Manifest.tsv / MosaicInstallerActions.dll。')
    }
    else {
        New-Item -ItemType Directory -Force -Path $variantRoot | Out-Null
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'installer/Package.wxs') -Destination $variantRoot
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'installer/Dialogs.wxs') -Destination $variantRoot
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'installer/Mosaic.Installer.wixproj') -Destination $variantRoot
        $packagePath = Join-Path $variantRoot 'Package.wxs'
        $text = Get-Content -Raw -LiteralPath $packagePath
        $newUpgrade = '{' + ([guid]::NewGuid().ToString().ToUpperInvariant()) + '}'
        $text = [regex]::Replace($text, 'UpgradeCode="\{4D2B073C-72D5-4C3A-B845-65FC2C52D23C\}"', ('UpgradeCode="' + $newUpgrade + '"'), 1)
        $text = [regex]::Replace($text, '(<Package\b[^>]*?Name=")Mosaic(")', ('${1}Mosaic Live Acceptance${2}'), 1)
        Set-Content -LiteralPath $packagePath -Value $text -Encoding UTF8
        $variantOut = Join-Path $variantRoot 'out'
        New-Item -ItemType Directory -Force -Path $variantOut | Out-Null
        $buildArgs = @(
            'build', (Join-Path $variantRoot 'Mosaic.Installer.wixproj'), '-c', 'Release',
            ('-p:ProductVersion=' + $variantVersion),
            ('-p:PayloadFile=' + $payloadWxs),
            ('-p:ActionsDll=' + $actionsDll),
            ('-p:ManifestFile=' + $manifest),
            ('-p:OutputPath=' + $variantOut)
        )
        & dotnet @buildArgs | Out-Null
        $buildCode = $LASTEXITCODE
        $variantMsi = Join-Path $variantOut ('Mosaic-' + $variantVersion + '-win-x64.msi')
        if ($buildCode -eq 0 -and (Test-Path -LiteralPath $variantMsi)) {
            Add-Step 'build-variant' 'Passed' 0 $variantMsi
        }
        else {
            Add-Step 'build-variant' 'Failed' $buildCode 'dotnet build 未生成变体 MSI。'
        }
    }

    if (-not (Test-Path -LiteralPath $variantMsi)) {
        Add-Step 'install' 'Skipped' 0 '变体包未生成，跳过安装。'
        Add-Step 'keep-data-branch' 'Skipped' 0 '需要交互式维护页，无人值守未执行。'
        Add-Step 'delete-data-branch' 'Skipped' 0 '需要交互式维护页，无人值守未执行。'
        Add-Step 'uninstall' 'Skipped' 0 '未安装，跳过卸载。'
    }
    else {
        # ---- 步骤 2：静默安装到临时目录 ----
        $installLog = Join-Path $evidenceRoot 'install.log'
        $installArgs = @('/i', ('"' + $variantMsi + '"'), '/qn', ('INSTALLFOLDER="' + $variantInstall + '"'), ('/l*v', ('"' + $installLog + '"')))
        $install = Start-Process -FilePath 'msiexec.exe' -ArgumentList $installArgs -Wait -PassThru
        $exe = Join-Path $variantInstall 'Mosaic.Desktop.exe'
        if ($install.ExitCode -eq 0 -and (Test-Path -LiteralPath $exe)) {
            Add-Step 'install' 'Passed' $install.ExitCode $variantInstall
        }
        else {
            Add-Step 'install' 'Failed' $install.ExitCode ('安装后未找到 ' + $exe)
        }

        # ---- 步骤 3、4：维护页交互（无人值守跳过）----
        Add-Step 'keep-data-branch' 'Skipped' 0 '启动 Mosaic.Desktop.exe --data-root 后需在 WPF 维护页点击「保留数据」，脚本不驱动交互界面；删除语义由单元测试的真实文件断言覆盖。'
        Add-Step 'delete-data-branch' 'Skipped' 0 '同上。Uninstall_data_targets_include_the_relocated_database_and_attachments 已用临时目录真实文件断言删除范围。'

        # ---- 步骤 5：静默卸载并断言清理 ----
        $uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
        $entry = Get-ChildItem -LiteralPath $uninstallKey -ErrorAction SilentlyContinue |
            ForEach-Object { Get-ItemProperty -LiteralPath $_.PSPath } |
            Where-Object { $_.DisplayName -eq 'Mosaic Live Acceptance' } |
            Select-Object -First 1
        if ($null -ne $entry) { $productCode = $entry.PSChildName }
        if ($null -eq $productCode) {
            Add-Step 'uninstall' 'Failed' -1 '未在卸载表登记中找到变体产品，无法卸载。'
        }
        else {
            $uninstallLog = Join-Path $evidenceRoot 'uninstall.log'
            $uninstall = Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/x', $productCode, '/qn', ('/l*v', ('"' + $uninstallLog + '"'))) -Wait -PassThru
            $stillThere = Test-Path -LiteralPath $exe
            if ($uninstall.ExitCode -eq 0 -and -not $stillThere) {
                Add-Step 'uninstall' 'Passed' $uninstall.ExitCode '安装目录已清理。'
            }
            else {
                Add-Step 'uninstall' 'Failed' $uninstall.ExitCode '卸载后安装目录仍在或有残留。'
            }
        }
    }
}
finally {
    $resultPath = Join-Path $evidenceRoot 'live-acceptance.json'
    [ordered]@{
        package = $resolvedPackage
        expectedVersion = $ExpectedVersion
        variantVersion = $variantVersion
        generatedAt = (Get-Date -Format 'o')
        live = $true
        steps = $steps
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $resultPath -Encoding UTF8
    if (Test-Path -LiteralPath $variantRoot) { Remove-Item -LiteralPath $variantRoot -Recurse -Force -ErrorAction SilentlyContinue }
    Write-LiveLog ('evidence: ' + $resultPath)
}
