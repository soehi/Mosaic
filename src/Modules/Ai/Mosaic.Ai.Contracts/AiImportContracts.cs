using Mosaic.Contracts;

namespace Mosaic.Ai.Contracts;

/// <summary>文档分析后列出的一条待导入任务。</summary>
public sealed record AiImportTask(string Title, string Notes);

/// <summary>一次文档分析的结果：来源文件名（不含扩展名）、任务列表与是否由 AI 生成。</summary>
public sealed record AiImportPlan(string SourceName, IReadOnlyList<AiImportTask> Tasks, bool AnalyzedByAi);

/// <summary>
/// 导入前分析文档：AI 已配置时把 Word/Markdown 正文交给 AI 列出任务；未配置时返回本地结构解析结果，
/// 由调用方列出后让用户选择拆分或合并。
/// </summary>
public interface IAiImportApi
{
    Task<OperationResult<AiImportPlan>> AnalyzeAsync(string path, CancellationToken cancellationToken = default);
}
