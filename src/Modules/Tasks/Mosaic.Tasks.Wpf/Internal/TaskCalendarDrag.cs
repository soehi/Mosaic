using System.Windows;

namespace Mosaic.Tasks.Wpf.Internal;


// 日历内拖拽只搬运任务 Id：放置端按当前列表快照回查该行，
// 避免把过期的 Revision 或整份 DTO 带进放置目标。仅用于页面内改期，
// 不与附件拖拽（TaskAttachmentDrag）共用格式，互不识别。
internal static class TaskCalendarDrag
{
    internal const string FormatName = "Mosaic.Tasks.CalendarTaskId";
    internal const DragDropEffects Effects = DragDropEffects.Move;

    internal static DataObject CreateData(TaskListItemViewModel item)
    {
        var data = new DataObject();
        data.SetData(FormatName, item.Id.ToString());
        return data;
    }

    internal static bool TryReadTaskId(IDataObject? data, out Guid taskId)
    {
        taskId = Guid.Empty;
        if (data is null || !data.GetDataPresent(FormatName)) return false;
        return data.GetData(FormatName) is string text
            && Guid.TryParse(text, out taskId)
            && taskId != Guid.Empty;
    }

    // DoDragDrop 阻塞到放置或取消，必须在 UI 线程同步调用；返回后调用方负责抑制本次点击。
    internal static DragDropEffects Run(DependencyObject source, DataObject data) =>
        DragDrop.DoDragDrop(source, data, Effects);
}
