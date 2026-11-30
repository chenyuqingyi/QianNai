using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FileFlow.Models;

namespace FileFlow.Services;

public sealed record DocExtract(string? Text, string? Caption, string? Error);

/// <summary>
/// 文档内容提取：直接解析 OOXML（docx/xlsx/pptx 本质是 ZIP+XML），
/// 不依赖 Office，也不引入商业渲染库。
/// </summary>
internal static class DocumentText
{
    private const int MaxChars = 30000;

    private static readonly HashSet<string> WordExt = new(StringComparer.OrdinalIgnoreCase) { "docx", "docm", "dotx" };
    private static readonly HashSet<string> ExcelExt = new(StringComparer.OrdinalIgnoreCase) { "xlsx", "xlsm", "xltx" };
    private static readonly HashSet<string> PptExt = new(StringComparer.OrdinalIgnoreCase) { "pptx", "pptm", "potx" };
    private static readonly HashSet<string> ZipExt = new(StringComparer.OrdinalIgnoreCase) { "zip", "jar", "apk", "epub", "war" };

    public static bool CanExtract(string ext)
        => WordExt.Contains(ext) || ExcelExt.Contains(ext) || PptExt.Contains(ext) || ZipExt.Contains(ext);

    public static DocExtract Extract(string path, string ext)
    {
        try
        {
            if (WordExt.Contains(ext)) return ExtractDocx(path);
            if (ExcelExt.Contains(ext)) return ExtractXlsx(path);
            if (PptExt.Contains(ext)) return ExtractPptx(path);
            if (ZipExt.Contains(ext)) return ListZip(path);
            return new DocExtract(null, null, "不支持的类型");
        }
        catch (InvalidDataException)
        {
            return new DocExtract(null, null, "文件不是有效的 Office / ZIP 格式");
        }
        catch (Exception ex)
        {
            return new DocExtract(null, null, ex.Message);
        }
    }

    // ---------------------------------------------------------------- Word
    private static DocExtract ExtractDocx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml");
        if (entry == null) return new DocExtract(null, null, "找不到文档正文");

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var sb = new StringBuilder();
        var tableParagraphs = new HashSet<XElement>();
        int paragraphs = 0, tables = 0;

        foreach (var node in doc.Descendants())
        {
            if (sb.Length > MaxChars) { sb.AppendLine("\n…（内容过长，已截断）"); break; }

            if (node.Name == w + "tbl")
            {
                tables++;
                AppendTable(sb, node, w);
                foreach (var p in node.Descendants(w + "p")) tableParagraphs.Add(p);
            }
            else if (node.Name == w + "p")
            {
                if (tableParagraphs.Contains(node)) continue;   // 表格内的段落已单独处理
                string line = ParagraphText(node, w).TrimEnd();
                paragraphs++;
                if (line.Length == 0) sb.AppendLine();
                else sb.AppendLine(line);
            }
        }

        string caption = $"Word 文字内容 · {paragraphs} 段" + (tables > 0 ? $" · {tables} 个表格" : "")
                         + " · 非排版还原";
        return new DocExtract(sb.ToString().Trim(), caption, null);
    }

    /// <summary>把一行表格渲染成 "│ A │ B │"，并按列宽补齐（中文算 2 宽度）。</summary>
    private static void AppendTable(StringBuilder sb, XElement table, XNamespace w)
    {
        var rows = table.Elements(w + "tr")
            .Select(tr => tr.Elements(w + "tc")
                .Select(tc => string.Join(" ", tc.Descendants(w + "p").Select(p => ParagraphText(p, w).Trim())))
                .ToList())
            .Where(r => r.Count > 0)
            .ToList();

        if (rows.Count == 0) return;

        int cols = Math.Min(10, rows.Max(r => r.Count));
        var widths = new int[cols];
        foreach (var row in rows)
            for (int i = 0; i < cols && i < row.Count; i++)
                widths[i] = Math.Max(widths[i], Math.Min(30, DisplayWidth(row[i])));

        foreach (var row in rows)
        {
            var line = new StringBuilder("│ ");
            for (int i = 0; i < cols; i++)
            {
                string cell = i < row.Count ? row[i] : "";
                line.Append(cell);
                int pad = widths[i] - DisplayWidth(cell);
                line.Append(new string(' ', Math.Max(1, pad + 2)));
                line.Append('│').Append(' ');
            }
            sb.AppendLine(line.ToString().TrimEnd());
        }
        sb.AppendLine();
    }

    private static string ParagraphText(XElement p, XNamespace w)
    {
        var parts = new StringBuilder();
        foreach (var node in p.Descendants())
        {
            if (node.Name == w + "t") parts.Append(node.Value);
            else if (node.Name == w + "tab") parts.Append("    ");
            else if (node.Name == w + "br") parts.Append('\n');
        }
        return parts.ToString();
    }

    /// <summary>显示宽度：中日韩字符按 2 个字符宽计算。</summary>
    private static int DisplayWidth(string s)
    {
        int width = 0;
        foreach (char c in s) width += IsWide(c) ? 2 : 1;
        return width;
    }

    private static bool IsWide(char c)
        => (c >= 0x1100 && c <= 0x115F) || (c >= 0x2E80 && c <= 0xA4CF)
           || (c >= 0xAC00 && c <= 0xD7A3) || (c >= 0xF900 && c <= 0xFAFF)
           || (c >= 0xFE30 && c <= 0xFE6F) || (c >= 0xFF00 && c <= 0xFF60)
           || (c >= 0xFFE0 && c <= 0xFFE6);

    // ---------------------------------------------------------------- Excel
    private static DocExtract ExtractXlsx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        // 共享字符串
        var shared = new List<string>();
        var sstEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (sstEntry != null)
        {
            using var sstStream = sstEntry.Open();
            var sst = XDocument.Load(sstStream);
            foreach (var si in sst.Descendants(s + "si"))
                shared.Add(string.Concat(si.Descendants(s + "t").Select(t => t.Value)));
        }

        var sheets = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
                        && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Length)
            .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        if (sheets.Count == 0) return new DocExtract(null, null, "找不到工作表");

        var sb = new StringBuilder();
        int totalRows = 0;

        foreach (var sheet in sheets)
        {
            if (sb.Length > MaxChars) break;
            sb.AppendLine("【" + Path.GetFileNameWithoutExtension(sheet.Name) + "】");

            using var stream = sheet.Open();
            var doc = XDocument.Load(stream);

            // 先把整张表读进来，按列宽对齐后再输出（等宽字体下才好看）
            var sheetRows = new List<List<string>>();

            foreach (var row in doc.Descendants(s + "row"))
            {
                if (sheetRows.Count >= 60) break;

                var cells = new List<string>();
                int lastCol = -1;
                foreach (var c in row.Elements(s + "c"))
                {
                    string cellRef = (string?)c.Attribute("r") ?? "";
                    int col = ColumnIndex(cellRef);
                    if (col > lastCol + 1)
                        for (int i = lastCol + 1; i < col && cells.Count < 20; i++) cells.Add("");
                    lastCol = col;

                    string type = (string?)c.Attribute("t") ?? "";
                    string value;
                    if (type == "s")
                    {
                        string raw = c.Element(s + "v")?.Value ?? "";
                        value = int.TryParse(raw, out int idx) && idx >= 0 && idx < shared.Count ? shared[idx] : raw;
                    }
                    else if (type == "inlineStr")
                    {
                        value = string.Concat(c.Descendants(s + "t").Select(x => x.Value));
                    }
                    else
                    {
                        value = c.Element(s + "v")?.Value ?? "";
                    }

                    if (cells.Count < 20) cells.Add(value.Trim());
                }

                if (cells.Any(v => !string.IsNullOrWhiteSpace(v))) sheetRows.Add(cells);
            }

            if (sheetRows.Count == 0) { sb.AppendLine("（空表）"); sb.AppendLine(); continue; }

            int cols = Math.Min(12, sheetRows.Max(r => r.Count));
            var widths = new int[cols];
            foreach (var r in sheetRows)
                for (int i = 0; i < cols && i < r.Count; i++)
                    widths[i] = Math.Max(widths[i], Math.Min(26, DisplayWidth(r[i])));

            foreach (var r in sheetRows)
            {
                var line = new StringBuilder();
                for (int i = 0; i < cols; i++)
                {
                    string cell = i < r.Count ? r[i] : "";
                    line.Append(cell);
                    if (i < cols - 1)
                        line.Append(new string(' ', Math.Max(2, widths[i] - DisplayWidth(cell) + 2)));
                }
                sb.AppendLine(line.ToString().TrimEnd());
            }

            totalRows += sheetRows.Count;
            sb.AppendLine();
        }

        return new DocExtract(sb.ToString().Trim(),
            $"表格内容 · 前 {sheets.Count} 个工作表 · {totalRows} 行", null);
    }

    private static int ColumnIndex(string cellRef)
    {
        int col = 0;
        foreach (char ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z') col = col * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') col = col * 26 + (ch - 'a' + 1);
            else break;
        }
        return Math.Max(0, col - 1);
    }

    // ---------------------------------------------------------------- PowerPoint
    private static DocExtract ExtractPptx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";

        var slides = zip.Entries
            .Select(e => (entry: e, m: Regex.Match(e.FullName, @"^ppt/slides/slide(\d+)\.xml$", RegexOptions.IgnoreCase)))
            .Where(x => x.m.Success)
            .OrderBy(x => int.Parse(x.m.Groups[1].Value))
            .Take(20)
            .ToList();

        if (slides.Count == 0) return new DocExtract(null, null, "找不到幻灯片");

        var sb = new StringBuilder();
        int index = 0;

        foreach (var (entry, _) in slides)
        {
            if (sb.Length > MaxChars) break;
            index++;
            sb.AppendLine($"—— 第 {index} 页 ——");

            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            foreach (var p in doc.Descendants(a + "p"))
            {
                string text = string.Concat(p.Descendants(a + "t").Select(t => t.Value)).Trim();
                if (text.Length > 0) sb.AppendLine(text);
            }
            sb.AppendLine();
        }

        return new DocExtract(sb.ToString().Trim(), $"幻灯片文字 · 前 {index} 页 · 非排版还原", null);
    }

    // ---------------------------------------------------------------- ZIP 目录
    private static DocExtract ListZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        long total = 0;
        var sb = new StringBuilder();
        sb.AppendLine($"共 {zip.Entries.Count} 项");
        sb.AppendLine();

        int shown = 0;
        foreach (var e in zip.Entries.OrderByDescending(e => e.Length))
        {
            if (sb.Length > MaxChars || shown >= 300) { sb.AppendLine("…"); break; }
            total += e.Length;
            string size = e.Length > 0 ? Format.Size(e.Length) : "—";
            sb.AppendLine($"{size,10}   {e.FullName}");
            shown++;
        }

        return new DocExtract(sb.ToString().Trim(),
            $"压缩包目录 · 共 {zip.Entries.Count} 项 · 解压后 {Format.Size(total)}", null);
    }
}
