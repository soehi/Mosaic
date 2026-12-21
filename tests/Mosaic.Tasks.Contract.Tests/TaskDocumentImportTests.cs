using System.IO.Compression;
using System.Text;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Tasks.Contract.Tests;

public sealed class TaskDocumentImportTests
{
    [Fact]
    public void Markdown_split_uses_headings_as_titles_and_body_as_notes()
    {
        const string markdown = "# 发布计划\n\n先完成回归。\n\n## 写说明\n\n更新变更记录。\n\n## 推送\n\n同步两个远端。\n";
        var document = TaskDocumentImport.ParseMarkdown("plan.md", markdown, TaskImportMode.Split);

        Assert.Equal("plan.md", document.FileName);
        Assert.Equal("发布计划", document.DocumentTitle);
        Assert.Equal(["发布计划", "写说明", "推送"], document.Drafts.Select(draft => draft.Title));
        Assert.Equal("先完成回归。", document.Drafts[0].Notes);
        Assert.Equal("更新变更记录。", document.Drafts[1].Notes);
        Assert.Equal("同步两个远端。", document.Drafts[2].Notes);
    }

    [Fact]
    public void Markdown_split_drops_title_only_heading_and_keeps_empty_sections()
    {
        const string markdown = "# 项目计划\n\n## 任务一\n\n内容一\n\n## 任务二\n\n## 任务三\n\n内容三\n";
        var document = TaskDocumentImport.ParseMarkdown("plan.md", markdown, TaskImportMode.Split);

        Assert.Equal("项目计划", document.DocumentTitle);
        Assert.Equal(["任务一", "任务二", "任务三"], document.Drafts.Select(draft => draft.Title));
        Assert.Equal("", document.Drafts[1].Notes);
    }

    [Fact]
    public void Markdown_merge_names_task_by_document_title_and_keeps_full_text()
    {
        const string markdown = "# 季度复盘\n\n第一条\n\n- 细节\n";
        var document = TaskDocumentImport.ParseMarkdown("review.md", markdown, TaskImportMode.Merge);

        var draft = Assert.Single(document.Drafts);
        Assert.Equal("季度复盘", draft.Title);
        Assert.Contains("第一条", draft.Notes);
        Assert.Contains("- 细节", draft.Notes);
    }

    [Fact]
    public void Markdown_without_headings_splits_list_items_and_falls_back_to_filename()
    {
        const string markdown = "- 买菜\n- [ ] 取快递\n3. 交报告\n";
        var document = TaskDocumentImport.ParseMarkdown("待办.md", markdown, TaskImportMode.Split);

        Assert.Equal("待办", document.DocumentTitle);
        Assert.Equal(["买菜", "取快递", "交报告"], document.Drafts.Select(draft => draft.Title));
    }

    [Fact]
    public void Markdown_without_structure_creates_single_task_from_filename()
    {
        var document = TaskDocumentImport.ParseMarkdown("notes.md", "只有一段普通文本。", TaskImportMode.Split);

        var draft = Assert.Single(document.Drafts);
        Assert.Equal("notes", draft.Title);
        Assert.Equal("只有一段普通文本。", draft.Notes);
    }

    [Fact]
    public void Docx_split_reads_heading_paragraphs_and_uses_core_title_as_document_title()
    {
        var bytes = BuildDocx(coreTitle: "季度计划", paragraphs:
        [
            ("Heading1", "市场调研"), ("", "收集三家竞品报价"), ("Heading2", "门店走访"), ("", "记录到访反馈")
        ]);
        var document = TaskDocumentImport.ParseDocx("plan.docx", bytes, TaskImportMode.Split);

        Assert.Equal("plan.docx", document.FileName);
        Assert.Equal("季度计划", document.DocumentTitle);
        Assert.Equal(["市场调研", "门店走访"], document.Drafts.Select(draft => draft.Title));
        Assert.Equal("收集三家竞品报价", document.Drafts[0].Notes);
        Assert.Equal("记录到访反馈", document.Drafts[1].Notes);
    }

    [Fact]
    public void Docx_merge_falls_back_to_first_heading_or_filename_and_keeps_all_paragraphs()
    {
        var bytes = BuildDocx(coreTitle: null, paragraphs: [("Title", "年度总结"), ("", "第一段"), ("", "第二段")]);
        var merged = TaskDocumentImport.ParseDocx("summary.docx", bytes, TaskImportMode.Merge);
        var draft = Assert.Single(merged.Drafts);
        Assert.Equal("年度总结", draft.Title);
        Assert.Equal("年度总结\n第一段\n第二段", draft.Notes);

        var untitled = BuildDocx(coreTitle: null, paragraphs: [("", "没有标题的正文")]);
        var fallback = TaskDocumentImport.ParseDocx("weekly-notes.docx", untitled, TaskImportMode.Merge);
        Assert.Equal("weekly-notes", fallback.DocumentTitle);
        Assert.Equal("weekly-notes", Assert.Single(fallback.Drafts).Title);
    }

    [Fact]
    public void ReadPlainText_reads_markdown_and_docx_text()
    {
        var root = Path.Combine(Path.GetTempPath(), "mosaic-import-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var md = Path.Combine(root, "a.md");
            File.WriteAllText(md, "# 标题\n正文");
            Assert.Equal("# 标题\n正文", TaskDocumentImport.ReadPlainText(md));

            var docx = Path.Combine(root, "b.docx");
            File.WriteAllBytes(docx, BuildDocx(coreTitle: null, paragraphs: [("Heading1", "第一节"), ("", "第二节")]));
            Assert.Equal("第一节\n第二节", TaskDocumentImport.ReadPlainText(docx));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Supported_extensions_cover_word_and_markdown_only()
    {
        Assert.True(TaskDocumentImport.IsSupported("C:/docs/plan.docx"));
        Assert.True(TaskDocumentImport.IsSupported("C:/docs/plan.MD"));
        Assert.True(TaskDocumentImport.IsSupported("C:/docs/plan.markdown"));
        Assert.False(TaskDocumentImport.IsSupported("C:/docs/plan.txt"));
        Assert.Throws<NotSupportedException>(() => TaskDocumentImport.Read("C:/docs/plan.txt", TaskImportMode.Split));
    }

    private static byte[] BuildDocx(string? coreTitle, (string Style, string Text)[] paragraphs)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var body = new StringBuilder();
            foreach (var (style, text) in paragraphs)
            {
                body.Append("<w:p>");
                if (style.Length > 0) body.Append($"<w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr>");
                body.Append($"<w:r><w:t>{text}</w:t></w:r></w:p>");
            }
            WriteEntry(archive, "word/document.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" + body + "</w:body></w:document>");
            if (coreTitle is not null)
            {
                WriteEntry(archive, "docProps/core.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?><cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>"
                    + coreTitle + "</dc:title></cp:coreProperties>");
            }
        }
        return buffer.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}
