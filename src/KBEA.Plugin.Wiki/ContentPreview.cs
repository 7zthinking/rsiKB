using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace KBEA.Core.Knowledge;

/// <summary>
/// 正文预览抽取器：把「能读出文字」的各种容器格式统一成一段纯文本，交给语义层做摘要输入。
/// 覆盖文本类、OOXML（docx/pptx/xlsx/odt/ods/odp）、PDF（尽力而为）、ZIP（条目清单）。
/// 抽不出可读文字时返回 null，由调用方决定是否走弱信号模式。
/// </summary>
/// <remarks>
/// 为什么需要它：实测 54 个文件的真实目录里，专题层只覆盖了 30 个 markdown，
/// 17 个 PDF、3 个 Office 文档、3 个压缩包全部没有摘要——覆盖率 55%。
/// 知识库里 PDF/Office 才是多数派，语义层对真实库几乎无效。
/// </remarks>
public static partial class ContentPreviewExtractor
{
    /// <summary>预览字符上限：实测这个量级能让 qwen3.5:4b 稳定产出含具体主体的摘要。</summary>
    public const int MaxChars = 2500;

    /// <summary>可读文本扩展名白名单。</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".mdx", ".txt", ".log", ".csv", ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".html", ".htm", ".css", ".sql", ".sh", ".bat", ".ps1",
        ".cs", ".py", ".js", ".ts", ".tsx", ".jsx", ".java", ".go", ".rs", ".c", ".h", ".cpp", ".hpp"
    };

    /// <summary>OOXML / ODF 容器：主文档条目名。</summary>
    private static readonly Dictionary<string, string[]> ContainerEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = ["word/document.xml"],
        [".odt"] = ["content.xml"],
        [".ods"] = ["content.xml"],
        [".odp"] = ["content.xml"]
    };

    /// <summary>抽取正文预览；抽不出可读文字返回 null。</summary>
    public static string? Extract(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        var extension = Path.GetExtension(filePath);

        try
        {
            string? text = extension.ToLowerInvariant() switch
            {
                var e when TextExtensions.Contains(e) => ReadPlainText(filePath),
                ".docx" or ".odt" or ".ods" or ".odp" => ReadContainerText(filePath, ContainerEntries[extension]),
                ".pptx" => ReadPptxText(filePath),
                ".xlsx" => ReadXlsxText(filePath),
                ".zip" => ReadZipListing(filePath),
                ".pdf" => ReadPdfText(filePath),
                _ => null
            };

            if (string.IsNullOrWhiteSpace(text)) return null;
            text = CollapseWhitespace(text);
            if (!LooksReadable(text)) return null;
            return text.Length > MaxChars ? text[..MaxChars] : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or NotSupportedException or ArgumentException)
        {
            // 抽不出正文不是错误：调用方回落弱信号模式或机械摘要
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>纯文本：读头部 8KB 字节后按 UTF-8 解码（与既有行为一致）。</summary>
    private static string ReadPlainText(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var buffer = new byte[8192];
        var read = stream.Read(buffer, 0, buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>OOXML/ODF 容器：读指定条目，去标签保留文字（段落间换行）。</summary>
    private static string? ReadContainerText(string filePath, string[] entryNames)
    {
        using var archive = ZipFile.OpenRead(filePath);
        var builder = new StringBuilder();
        foreach (var name in entryNames)
        {
            var entry = archive.GetEntry(name);
            if (entry is null) continue;
            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            AppendXmlText(builder, reader.ReadToEnd());
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>pptx：按幻灯片顺序拼接前若干张的文本（封面与目录最能说明主题）。</summary>
    private static string? ReadPptxText(string filePath)
    {
        using var archive = ZipFile.OpenRead(filePath);
        var slides = archive.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase)
                        && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => SlideIndex(e.FullName))
            .Take(12)
            .ToList();
        if (slides.Count == 0) return null;

        var builder = new StringBuilder();
        foreach (var slide in slides)
        {
            using var stream = slide.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            AppendXmlText(builder, reader.ReadToEnd());
            builder.Append('\n');
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static int SlideIndex(string fullName)
    {
        var match = Regex.Match(fullName, @"slide(\d+)\.xml$", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var index) ? index : int.MaxValue;
    }

    /// <summary>xlsx：共享字符串表即表头与常用词，比单元格坐标更有语义价值。</summary>
    private static string? ReadXlsxText(string filePath)
    {
        using var archive = ZipFile.OpenRead(filePath);
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return null;
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var builder = new StringBuilder();
        AppendXmlText(builder, reader.ReadToEnd());
        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>把 XML 里的文字抽出来：段落结束转换行，其余标签直接删除（同段 run 之间不插空格）。</summary>
    private static void AppendXmlText(StringBuilder builder, string xml)
    {
        if (string.IsNullOrEmpty(xml)) return;
        var text = ParagraphBreakPattern().Replace(xml, "\n");
        text = TagPattern().Replace(text, string.Empty);
        text = System.Net.WebUtility.HtmlDecode(text);
        builder.Append(text);
    }

    [GeneratedRegex(@"</(?:w:p|a:p|text:p|table:table-row)>")]
    private static partial Regex ParagraphBreakPattern();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagPattern();

    /// <summary>压缩包：条目清单就是最好的语义线索（「内含 11 个案例 md」）。</summary>
    private static string? ReadZipListing(string filePath)
    {
        using var archive = ZipFile.OpenRead(filePath);
        var names = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name))
            .Select(e => e.FullName)
            .Take(30)
            .ToList();
        if (names.Count == 0) return null;
        var total = archive.Entries.Count(e => !string.IsNullOrEmpty(e.Name));
        return $"压缩包内含 {total} 个文件：{string.Join('、', names)}";
    }

    /// <summary>
    /// PDF：尽力而为抽取文本流里的可见文字。
    /// 只处理 FlateDecode 流中 `(...) Tj` / `[...] TJ` 形式的字面文本；
    /// 中文 PDF 普遍用 CID 字体（文本是十六进制字形码），抽不出可读文字时返回 null——
    /// 这是预期结果，调用方会改走弱信号模式，而不是拿乱码去喂模型。
    /// </summary>
    private static string? ReadPdfText(string filePath)
    {
        var info = new FileInfo(filePath);
        var scanBytes = (int)Math.Min(info.Length, 4 * 1024 * 1024);
        if (scanBytes <= 0) return null;

        var buffer = new byte[scanBytes];
        using (var stream = File.OpenRead(filePath))
        {
            var read = stream.Read(buffer, 0, scanBytes);
            if (read <= 0) return null;
            scanBytes = read;
        }

        var raw = Encoding.Latin1.GetString(buffer, 0, scanBytes);
        var builder = new StringBuilder();
        var attempts = 0;

        foreach (Match match in StreamStartPattern().Matches(raw))
        {
            if (++attempts > 40) break;
            var start = match.Index + match.Length;
            var end = raw.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end <= start) continue;

            var length = end - start;
            if (length <= 2) continue;
            var decoded = TryInflate(buffer, start, length);
            if (decoded is null) continue;
            AppendPdfText(builder, decoded);
            if (builder.Length > MaxChars * 4) break;
        }

        // 未压缩的文本流（部分生成器直接写明文）也扫一遍
        if (builder.Length == 0) AppendPdfText(builder, raw);

        return builder.Length == 0 ? null : builder.ToString();
    }

    [GeneratedRegex(@"stream\r?\n")]
    private static partial Regex StreamStartPattern();

    /// <summary>解压一段 zlib 流（PDF 的 FlateDecode 即 zlib）；失败返回 null。</summary>
    private static string? TryInflate(byte[] buffer, int start, int length)
    {
        try
        {
            using var input = new MemoryStream(buffer, start, length);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[8192];
            var total = 0;
            int read;
            while ((read = zlib.Read(chunk, 0, chunk.Length)) > 0)
            {
                output.Write(chunk, 0, read);
                total += read;
                if (total > 512 * 1024) break;
            }

            return total == 0 ? null : Encoding.Latin1.GetString(output.ToArray());
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>从 PDF 内容流里取出括号字面文本。</summary>
    private static void AppendPdfText(StringBuilder builder, string content)
    {
        foreach (Match match in PdfLiteralPattern().Matches(content))
        {
            var literal = match.Groups[1].Value;
            if (literal.Length == 0) continue;
            builder.Append(UnescapePdfLiteral(literal));
        }

        builder.Append(' ');
    }

    [GeneratedRegex(@"\((?:\\.|[^\\()])*\)")]
    private static partial Regex PdfLiteralPattern();

    private static string UnescapePdfLiteral(string literal)
    {
        var inner = literal[1..^1];
        if (!inner.Contains('\\', StringComparison.Ordinal)) return inner;
        var builder = new StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c != '\\' || i + 1 >= inner.Length) { builder.Append(c); continue; }
            var next = inner[++i];
            switch (next)
            {
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'b' or 'f': break;
                default: builder.Append(next); break;
            }
        }

        return builder.ToString();
    }

    /// <summary>压缩空白：换行保留为分隔，其余空白合并。</summary>
    private static string CollapseWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        var lastSpace = false;
        foreach (var c in text)
        {
            if (c == '\n' || c == '\r')
            {
                if (builder.Length > 0 && builder[^1] != '\n') builder.Append('\n');
                lastSpace = true;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace && builder.Length > 0) builder.Append(' ');
                lastSpace = true;
                continue;
            }

            builder.Append(c);
            lastSpace = false;
        }

        return builder.ToString().Trim();
    }

    /// <summary>
    /// 可读性判定：过滤掉乱码、十六进制字形码、XML 残片。
    /// 判据是非空白字符里「中日韩表意文字 + 字母数字」的占比不低于 60%，且总长足够。
    /// </summary>
    internal static bool LooksReadable(string text)
    {
        if (text.Length < 20) return false;
        var total = 0;
        var readable = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            total++;
            if (IsCjk(c) || char.IsLetterOrDigit(c)) readable++;
        }

        return total > 0 && (double)readable / total >= 0.6;
    }

    private static bool IsCjk(char c) =>
        c is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF' or >= '\u3040' and <= '\u30FF';
}
