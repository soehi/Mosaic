# N38 附件关闭三缺陷：预修复复现与修复后验收（实机）

- 日期：2026-12-09
- 基线：`fix/review-rework-1208` @ c2f07cc（工作树仅含本修复改动）
- 产物：`src/Mosaic.Desktop/bin/Release/net10.0-windows/Mosaic.Desktop.exe`
- 驱动：`repro_close.py`（pywinauto uia 后端 + WM_CLOSE），数据根为一次性临时目录（`%TEMP%\n38-repro-root`），`desktop.closeBehavior` 直写临时库 settings 表；不触碰真实数据。
- 测试：`dotnet build -c Release` 后运行 `Mosaic.Wpf.Tests.exe -noLogo`，237 通过 / 0 失败（含 3 条新增回归）。

## 缺陷定性（预修复，基线产物）

| 场景 | closeBehavior | 表现 |
| --- | --- | --- |
| 脏标题 + 待添加附件，点 X | Reside（默认驻留） | **无任何对话框，窗口直接隐藏驻留**，编辑器草稿与待添加附件继续存活；进程存活。`result-dirty-attachment-Reside.json` |
| 脏标题 + 待添加附件，点 X | Exit | 三键对话框正常弹出（守卫只看标题/备注，IsDirty 为 true）。`result-dirty-attachment-Exit.json` |
| 仅待添加附件（文本未动），点 X | Exit | **不弹框直接关闭**：附件清单在保存前无任何持久化痕迹，静默丢弃。`result-pending-only-Exit.json` |

待添加附件暂存态截图：`shot-before-close.png`（行尾「保存后添加」标签）。

## 修复内容

- `TaskEditorViewModel.IsDirty` 纳入 `PendingAttachments.Count > 0`；暂存/移除时通知 `IsDirty`（缺陷①③）。
- 新增 `RemovePendingAttachment`：仅内存移除，不落库、不产生 TaskChange。
- `TasksViewModel.CanLeaveAsync` 的 Discard 分支改为 `Editor.Load(Editor.Current)` 重置草稿（丢弃待添加附件）后再放行（缺陷①）。
- `ShutdownCoordinator` 驻留分支先 `await shell.CanCloseAsync()`，取消则不驻留；`_requesting` 防重入保持（缺陷①驻留路径）。
- `TaskEditorView.xaml` 待添加附件行加 ✕ 按钮（`RemovePendingAttachment` AutomationId，zh/en tooltip 复用 `Tasks.Attachments.Remove`）；code-behind 加 `PendingAttachmentRemove_Click`（缺陷③ UI）。

## 修复后验收（新 Release 产物，实机）

| 场景 | choice | 结果 |
| --- | --- | --- |
| Reside + 脏标题 + 待添加附件 | cancel | 弹三键对话框 → 取消 → 主窗口保持可见、进程存活、不驻留。`result-dirty-attachment-Reside.json`（覆盖写）、`shot-dialog-reside-cancel.png` |
| Reside + 脏标题 + 待添加附件 | discard | 弹框 → 放弃 → 窗口隐藏驻留（边缘入口出现）、进程存活。`result-dirty-attachment-Reside.json` |
| Exit + 仅待添加附件 | — | 弹三键对话框（修复前不弹）。`result-pending-only-Exit.json` |
| Exit + 脏标题 | save | 弹框 → 保存 → 正常退出、进程结束（原保存/退出路径无回归）。`result-dirty-only-Exit.json` |
| Exit + 待添加附件点 ✕ 取消后点 X | — | ✕ 行消失；X 直接关闭，无对话框（草稿已不脏）。脚本内联断言 `found_x_button=true, row_removed_after_click=true, dialog_appeared_after_x=false` |

对话框文案：`未保存的更改 — 当前编辑尚未保存。是：保存并离开 否：放弃更改 取消：继续编辑`。

## 测试回归（PresentationTests 新增 3 条）

- `Pending_attachment_counts_as_unsaved_and_leave_follows_the_three_way_choice`
- `Editing_and_staging_attachments_write_nothing_until_explicit_save`
- `Pending_attachment_can_be_cancelled_before_save_and_is_not_flushed`

全套 237/237 通过（xunit.v3 exe 直跑，约 18.6s）。
