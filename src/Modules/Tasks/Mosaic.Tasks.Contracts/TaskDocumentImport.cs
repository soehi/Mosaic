using System.IO.Compression;
using System.Xml.Linq;

namespace Mosaic.Tasks.Contracts;

/// <summary>导入方式：拆分为多条任务，或整篇文档合并成一条任务。</summary>
public enum TaskImportMode
{
    Split,
    Merge
}

/// <summary>解析出的一条待导入任务。</summary>
public sealed record TaskImportDraft(string Title, string Notes);

/// <summary>单份文档的解析结果：文档标题 + 待导入任务草稿。</summary>
public sealed record TaskImportDocument(string FileName, string DocumentTitle, IReadOnlyList<TaskImportDraft> Drafts);

/// <summary>
/// 从 Word (.docx) 与 Markdown (.md/.markdown) 文档生成待导入任务。
/// 拆分模式按文档结构（标题 / 列表项）生成多条任务，任务名取各级标题；
/// 合并模式把整篇文档作为一条任务，任务名取文档标题（首个一级标题 / Word 文档属性标题），没有标题时回退文件名。
/// </summary>
public static class TaskDocumentImport
{
    public static IReadOnlyList<string> SupportedExtensions { get; } = [".md", ".markdown", ".docx"];

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static TaskImportDocument Read(string path, TaskImportMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".md" or ".markdown" => ParseMarkdown(path, File.ReadAllText(path), mode),
            ".docx" => ParseDocx(path, File.ReadAllBytes(path), mode),
            _ => throw new NotSupportedException("仅支持 .docx 与 .md 文件。")
        };
    }

    public static TaskImportDocument ParseMarkdown(string path, string content, TaskImportMode mode)
    {
        var fileName = Path.GetFileName(path);
        var text = (content ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n');
        var headings = new List<(int Index, string Title)>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (MarkdownHeading(lines[i]) is { } heading) headings.Add((i, heading));
        }
        var documentTitle = headings.Count > 0 ? headings[0].Title : Stem(fileName);
        if (mode == TaskImportMode.Merge)
            return new(fileName, documentTitle, [new(documentTitle, text.Trim())]);

        var drafts = new List<TaskImportDraft>();
        if (headings.Count > 0)
        {
            for (var h = 0; h < headings.Count; h++)
            {
                var start = headings[h].Index + 1;
                var end = h + 1 < headings.Count ? headings[h + 1].Index : lines.Length;
                drafts.Add(new(headings[h].Title, string.Join("\n", lines[start..end]).Trim()));
            }
            // 首个标题若没有正文，视为文档标题而不是任务；其余标题（含无正文的列表式标题）都保留。
            if (drafts.Count > 1 && drafts[0].Notes.Length == 0) drafts.RemoveAt(0);
        }
        else
        {
            foreach (var line in lines)
            {
                if (MarkdownListItem(line) is { } item) drafts.Add(new(item, string.Empty));
            }
            if (drafts.Count == 0 && text.Trim().Length > 0) drafts.Add(new(documentTitle, text.Trim()));
        }
        return new(fileName, documentTitle, drafts);
    }

    /// <summary>读取文档纯文本（Word 按段落换行拼接，Markdown 原文），供 AI 分析文件内容。</summary>
    public static string ReadPlainText(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".md" or ".markdown" => File.ReadAllText(path),
            ".docx" => string.Join("\n", ExtractDocx(File.ReadAllBytes(path)).Paragraphs.Select(p => p.Text)),
            _ => throw new NotSupportedException("仅支持 .docx 与 .md 文件。")
        };
    }

    private static (List<(string Text, bool Heading, bool List)> Paragraphs, string? CoreTitle) ExtractDocx(byte[] content)
    {
        var paragraphs = new List<(string Text, bool Heading, bool List)>();
        string? coreTitle = null;
        using (var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read))
        {
            if (archive.GetEntry("word/document.xml") is { } document)
            {
                using var stream = document.Open();
                var xml = XDocument.Load(stream);
                XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
                foreach (var paragraph in xml.Descendants(w + "p"))
                {
                    var text = string.Concat(paragraph.Descendants(w + "t").Select(t => t.Value)).Trim();
                    if (text.Length == 0) continue;
                    var properties = paragraph.Element(w + "pPr");
                    var style = properties?.Element(w + "pStyle")?.Attribute(w + "val")?.Value ?? string.Empty;
                    var heading = style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
                        || style.Equals("Title", StringComparison.OrdinalIgnoreCase)
                        || style.Equals("Subtitle", StringComparison.OrdinalIgnoreCase)
                        || style.StartsWith("标题", StringComparison.Ordinal);
                    var list = properties?.Element(w + "numPr") is not null;
                    paragraphs.Add((text, heading, list));
                }
            }
            if (archive.GetEntry("docProps/core.xml") is { } core)
            {
                using var stream = core.Open();
                var xml = XDocument.Load(stream);
                XNamespace dc = "http://purl.org/dc/elements/1.1/";
                coreTitle = xml.Descendants(dc + "title").FirstOrDefault()?.Value.Trim();
            }
        }
        return (paragraphs, coreTitle);
    }

    public static TaskImportDocument ParseDocx(string path, byte[] content, TaskImportMode mode)
    {
        var fileName = Path.GetFileName(path);
        var (paragraphs, coreTitle) = ExtractDocx(content);
        var firstHeading = paragraphs.FirstOrDefault(p => p.Heading).Text;
        var documentTitle = !string.IsNullOrWhiteSpace(coreTitle)
            ? coreTitle!
            : !string.IsNullOrWhiteSpace(firstHeading) ? firstHeading : Stem(fileName);
        var allText = string.Join("\n", paragraphs.Select(p => p.Text));
        if (mode == TaskImportMode.Merge)
            return new(fileName, documentTitle, [new(documentTitle, allText)]);

        var drafts = new List<TaskImportDraft>();
        if (paragraphs.Any(p => p.Heading))
        {
            for (var i = 0; i < paragraphs.Count; i++)
            {
                if (!paragraphs[i].Heading) continue;
                var body = new List<string>();
                for (var j = i + 1; j < paragraphs.Count && !paragraphs[j].Heading; j++) body.Add(paragraphs[j].Text);
                drafts.Add(new(paragraphs[i].Text, string.Join("\n", body)));
            }
            // 首个标题若没有正文，视为文档标题而不是任务；其余标题（含无正文的列表式标题）都保留。
            if (drafts.Count > 1 && drafts[0].Notes.Length == 0) drafts.RemoveAt(0);
        }
        if (drafts.Count == 0)
        {
            foreach (var paragraph in paragraphs.Where(p => p.List)) drafts.Add(new(paragraph.Text, string.Empty));
        }
        if (drafts.Count == 0 && allText.Length > 0) drafts.Add(new(documentTitle, allText));
        return new(fileName, documentTitle, drafts);
    }

    private static string? MarkdownHeading(string line)
    {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith('#')) return null;
        var level = 0;
        while (level < trimmed.Length && trimmed[level] == '#') level++;
        if (level is 0 or > 6) return null;
        if (level >= trimmed.Length || (trimmed[level] != ' ' && trimmed[level] != '\t')) return null;
        var title = trimmed[level..].Trim().TrimEnd('#').Trim();
        return title.Length == 0 ? null : title;
    }

    private static string? MarkdownListItem(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0) return null;
        string rest;
        if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal)
            || trimmed.StartsWith("+ ", StringComparison.Ordinal))
        {
            rest = trimmed[2..];
        }
        else
        {
            var i = 0;
            while (i < trimmed.Length && char.IsDigit(trimmed[i])) i++;
            if (i == 0 || i + 1 >= trimmed.Length || (trimmed[i] != '.' && trimmed[i] != ')') || trimmed[i + 1] != ' ')
                return null;
            rest = trimmed[(i + 2)..];
        }
        rest = rest.Trim();
        if (rest.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("[X] ", StringComparison.Ordinal))
            rest = rest[4..].Trim();
        else if (rest.StartsWith("[ ] ", StringComparison.Ordinal)) rest = rest[4..].Trim();
        return rest.Length == 0 ? null : rest;
    }

    private static string Stem(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return string.IsNullOrWhiteSpace(stem) ? fileName : stem;
    }
}
