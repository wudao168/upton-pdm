using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Xml;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

internal sealed class CalculatorPdfRenderer(IConfiguration configuration, ILogger<CalculatorPdfRenderer> logger)
{
    internal const int MaxMarkupLength = 8 * 1024 * 1024;
    private const int MaxPdfLength = 64 * 1024 * 1024;
    private const string HtmlNamespace = "http://www.w3.org/1999/xhtml";
    private const string SvgNamespace = "http://www.w3.org/2000/svg";
    private const string InvalidContent = "报告内容无效或超过导出上限，请检查数据后重新导出。";
    private const string RenderFailure = "报告 PDF 生成失败，请稍后重试。";
    private const string PrintSettings = """
        :root {
          --pdm-surface: #fff;
          --pdm-text: #162c27;
          --pdm-text-soft: #48605a;
          --pdm-border: #d7e1db;
          --pdm-theme-accent: #008a6b;
          --pdm-green: #15803d;
          --pdm-orange: #92400e;
          --pdm-danger: #a22b1c;
          color: #162c27;
          -webkit-print-color-adjust: exact;
          print-color-adjust: exact;
        }
        @page pdm-cycle-time { size: A4 landscape; }
        """;
    private static readonly Lazy<string> Styles = new(() => string.Join('\n',
        Resource("tokens.css"), Resource("cycleTime.css"), Resource("gageStudy.css"), PrintSettings));
    private static readonly Lazy<string> Logo = new(() =>
        "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(Resource("logo.svg"))));
    private static readonly HashSet<string> HtmlTags = new(StringComparer.Ordinal)
    {
        "article", "b", "br", "col", "colgroup", "div", "h1", "h2", "h3", "h4", "header",
        "i", "img", "p", "section", "small", "span", "strong", "table", "tbody", "td", "th",
        "thead", "time", "tr",
    };
    private static readonly HashSet<string> SvgTags = new(StringComparer.Ordinal)
    {
        "svg", "defs", "g", "rect", "line", "circle", "path", "polyline", "text", "title",
        "pattern", "clipPath",
    };
    private static readonly HashSet<string> SvgNumericAttributes = new(StringComparer.Ordinal)
    {
        "x", "y", "x1", "y1", "x2", "y2", "cx", "cy", "dx", "dy", "r", "rx", "ry", "width",
        "height", "opacity", "fill-opacity", "stroke-opacity", "stroke-width", "stroke-dasharray",
        "font-size", "font-weight", "viewBox", "points",
    };
    private static readonly Regex SvgNumbers = new(@"\A[-+ .,%0-9eEhHmMxX]*\z", RegexOptions.NonBacktracking);
    private static readonly Regex SvgPath = new(@"\A[-+ .,0-9eEaAcChHlLmMqQsStTvVzZ]+\z", RegexOptions.NonBacktracking);
    private static readonly Regex FragmentId = new(@"\Act[A-Za-z0-9_-]{1,62}\z", RegexOptions.NonBacktracking);
    private static readonly Regex SolidPaint = new(
        @"\A(?:#[0-9a-fA-F]{3,8}|none|currentColor|transparent|black|white|var\(--pdm-(?:theme-accent|action-confirm|orange|surface|border)\))\z",
        RegexOptions.NonBacktracking);
    private static readonly Regex LegendPaint = new(
        @"\A(?:#[0-9a-fA-F]{3,8}|rgb\([0-9]{1,3}, ?[0-9]{1,3}, ?[0-9]{1,3}\))\z", RegexOptions.NonBacktracking);
    private static readonly Regex ColumnWidth = new(@"\A(?:100|[0-9]{1,2}(?:\.[0-9]{1,3})?)%\s*(?:!important)?\z", RegexOptions.NonBacktracking);
    private static readonly Regex AxisGutter = new(@"\A[0-9]{1,2}ch\z", RegexOptions.NonBacktracking);
    private readonly SemaphoreSlim capacity = new(Math.Clamp(configuration.GetValue("CalculatorReportPdf:MaxConcurrentExports", 2), 1, 4));
    private string? preferredExecutable;

    public async Task<byte[]> RenderAsync(string markup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(markup) || markup.Length > MaxMarkupLength)
            throw new PdmRuleException(InvalidContent);
        if (!await capacity.WaitAsync(0, cancellationToken))
            throw new PdmRuleException("报告导出任务较多，请稍后重试。");

        DirectoryInfo? directory = null;
        try
        {
            var total = Stopwatch.StartNew();
            cancellationToken.ThrowIfCancellationRequested();
            var html = BuildDocument(markup);
            var preparedMs = total.ElapsedMilliseconds;
            var preferred = Volatile.Read(ref preferredExecutable);
            var executables = ResolveExecutables(configuration["CalculatorReportPdf:ChromiumExecutable"])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(path => path == preferred)
                .ToArray();
            if (executables.Length == 0)
                throw new PdmRuleException("服务器暂未配置 PDF 导出程序，请联系管理员。");
            directory = Directory.CreateTempSubdirectory("uplm-calculator-pdf-");
            var source = Path.Combine(directory.FullName, "report.html");
            await File.WriteAllTextAsync(source, html, Encoding.UTF8, cancellationToken);
            var renderStart = total.ElapsedMilliseconds;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("CalculatorReportPdf:TimeoutSeconds", 30), 5, 90)));
            for (var index = 0; index < executables.Length; index++)
            {
                var executable = executables[index];
                byte[]? bytes;
                try
                {
                    bytes = await RenderWithBrowserAsync(executable, directory.FullName, source, index, timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new PdmRuleException("报告 PDF 生成超时，请减少报告数据后重试。");
                }
                catch (Win32Exception error)
                {
                    logger.LogWarning(error, "无法启动计算报告 PDF 渲染程序 {Browser}。", Path.GetFileName(executable));
                    continue;
                }

                if (bytes is null) continue;
                Volatile.Write(ref preferredExecutable, executable);
                logger.LogInformation(
                    "计算报告 PDF 导出 {MarkupLength} 字符、{PdfLength} 字节，准备 {PreparedMs} 毫秒，渲染 {RenderMs} 毫秒，总计 {TotalMs} 毫秒，程序 {Browser}，尝试 {Attempts} 次。",
                    markup.Length, bytes.Length, preparedMs, total.ElapsedMilliseconds - renderStart, total.ElapsedMilliseconds,
                    Path.GetFileName(executable), index + 1);
                return bytes;
            }
            throw new PdmRuleException(RenderFailure);
        }
        catch (Exception error) when (error is not (OperationCanceledException or PdmRuleException))
        {
            logger.LogWarning(error, "计算报告 PDF 导出失败。");
            throw new PdmRuleException(RenderFailure);
        }
        finally
        {
            try { directory?.Delete(recursive: true); }
            catch (IOException) { logger.LogWarning("未能清理计算报告 PDF 临时目录。"); }
            catch (UnauthorizedAccessException) { logger.LogWarning("未能清理计算报告 PDF 临时目录。"); }
            finally { capacity.Release(); }
        }
    }

    private async Task<byte[]?> RenderWithBrowserAsync(string executable, string directory, string source, int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = Path.Combine(directory, $"report-{index}.pdf");
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "--headless", "--disable-gpu", "--disable-background-networking", "--disable-component-update",
            // Keep the automation process attached when the Windows API runs elevated.
            "--enable-automation", "--disable-extensions", "--disable-sync", "--no-first-run", "--no-default-browser-check",
            "--host-resolver-rules=MAP * ~NOTFOUND", "--no-pdf-header-footer",
            "--user-data-dir=" + Path.Combine(directory, $"profile-{index}"), "--print-to-pdf=" + output,
            new Uri(source).AbsoluteUri,
        })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("PDF 导出进程未启动。");
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
        var stderr = ReadBrowserDiagnosticsAsync(process.StandardError, cancellationToken);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(cancellationToken), stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            throw;
        }

        var pdf = new FileInfo(output);
        if (process.ExitCode != 0 || !pdf.Exists || pdf.Length is < 5 or > MaxPdfLength)
        {
            logger.LogWarning("计算报告 PDF 程序 {Browser} 未返回有效文件，退出码 {ExitCode}，文件大小 {Length}，诊断 {Diagnostic}。",
                Path.GetFileName(executable), process.ExitCode, pdf.Exists ? pdf.Length : null, await stderr);
            return null;
        }
        var bytes = await File.ReadAllBytesAsync(output, cancellationToken);
        if (bytes.AsSpan().StartsWith("%PDF-"u8)) return bytes;
        logger.LogWarning("计算报告 PDF 程序 {Browser} 返回了无效文件头。", Path.GetFileName(executable));
        return null;
    }

    private static async Task<string> ReadBrowserDiagnosticsAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        const int limit = 2048;
        var text = new StringBuilder(limit);
        var buffer = new char[limit];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            text.Append(buffer, 0, Math.Min(count, limit - text.Length));
        return text.ToString().Trim();
    }

    internal static string BuildDocument(string markup)
    {
        if (string.IsNullOrEmpty(markup) || markup.Length > MaxMarkupLength)
            throw new PdmRuleException(InvalidContent);
        using var source = new StringReader(markup);
        using var xml = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxMarkupLength,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        });
        var html = new StringBuilder(markup.Length + Styles.Value.Length);
        html.Append("""
            <!doctype html>
            <html class="pdm-cycle-time-printing" lang="zh-CN">
            <head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>计算报告</title><style>
            """);
        html.Append(Styles.Value);
        html.Append("</style></head><body>");

        var nodeCount = 0;
        var hasHeader = false;
        var hasBody = false;
        var hasLogo = false;
        try
        {
            while (xml.Read())
            {
                if (++nodeCount > 600_000 || xml.Depth > 64) throw new PdmRuleException(InvalidContent);
                switch (xml.NodeType)
                {
                    case XmlNodeType.Element:
                        var name = xml.LocalName;
                        var svg = xml.NamespaceURI == SvgNamespace;
                        if (svg ? !SvgTags.Contains(name) : xml.NamespaceURI is not ("" or HtmlNamespace) || !HtmlTags.Contains(name))
                            throw new PdmRuleException(InvalidContent);
                        var classes = ClassNames(xml.GetAttribute("class"));
                        if (xml.Depth == 0 && (name != "div" || !classes.Contains("cycle-time-print")))
                            throw new PdmRuleException(InvalidContent);
                        hasHeader |= name == "header" && classes.Contains("ct-paper-header");
                        hasBody |= name == "article" && classes.Contains("ct-paper");
                        html.Append('<').Append(name);
                        if (name == "img")
                        {
                            if (hasLogo) throw new PdmRuleException(InvalidContent);
                            hasLogo = true;
                            Attribute(html, "src", Logo.Value);
                            Attribute(html, "alt", "UPTON");
                        }
                        if (classes.Length != 0) Attribute(html, "class", string.Join(' ', classes));
                        while (xml.MoveToNextAttribute())
                        {
                            if (xml.NamespaceURI.Length != 0) continue;
                            var value = AllowedAttribute(name, svg, xml.LocalName, xml.Value);
                            if (value != null) Attribute(html, xml.LocalName, value);
                        }
                        xml.MoveToElement();
                        html.Append('>');
                        if (xml.IsEmptyElement && !IsHtmlVoid(name)) html.Append("</").Append(name).Append('>');
                        break;
                    case XmlNodeType.EndElement:
                        if (!IsHtmlVoid(xml.LocalName)) html.Append("</").Append(xml.LocalName).Append('>');
                        break;
                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                    case XmlNodeType.SignificantWhitespace:
                    case XmlNodeType.Whitespace:
                        html.Append(HtmlEncoder.Default.Encode(xml.Value));
                        break;
                }
            }
        }
        catch (XmlException)
        {
            throw new PdmRuleException(InvalidContent);
        }
        if (!hasHeader || !hasBody || !hasLogo) throw new PdmRuleException(InvalidContent);
        return html.Append("</body></html>").ToString();
    }

    private static string[] ClassNames(string? classes) => classes is null ? [] :
        classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(value => value.Length <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
                (value.StartsWith("ct-", StringComparison.Ordinal) || value.StartsWith("gs-", StringComparison.Ordinal) ||
                 value is "cycle-time-print" or "has-document-number" or "is-danger" or "pdm-stat-card"))
            .Distinct(StringComparer.Ordinal).ToArray();

    private static string? AllowedAttribute(string tag, bool svg, string name, string value)
    {
        if (value.Length > (name is "points" or "d" ? 96_000 : 512)) return null;
        if (name == "style" && !svg)
        {
            var style = value.Trim().TrimEnd(';').Trim();
            var separator = style.IndexOf(':');
            if (separator < 0) return null;
            var key = style[..separator].Trim();
            var setting = style[(separator + 1)..].Trim();
            return (tag, key) switch
            {
                ("div", "--gs-axis-gutter") when AxisGutter.IsMatch(setting) => key + ":" + setting,
                ("i", "background-color") when LegendPaint.IsMatch(setting) => key + ":" + setting,
                ("col", "width") when ColumnWidth.IsMatch(setting) => key + ":" + setting,
                _ => null,
            };
        }
        if (name is "aria-label" or "title" or "datetime") return value;
        if (name == "aria-hidden" || !svg && name == "data-gage-pass") return value is "true" or "false" ? value : null;
        if (name == "role") return value is "presentation" or "group" or "img" ? value : null;
        if (!svg)
        {
            if (name == "scope") return tag == "th" && value is "col" or "row" ? value : null;
            if (name is "rowspan" or "colspan" && tag is "td" or "th" &&
                int.TryParse(value, out var span) && span is >= 1 and <= 40)
                return span.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return null;
        }
        if (SvgNumericAttributes.Contains(name)) return SvgNumbers.IsMatch(value) ? value : null;
        return name switch
        {
            "d" when SvgPath.IsMatch(value) => value,
            "id" when FragmentId.IsMatch(value) => value,
            "fill" or "stroke" when SolidPaint.IsMatch(value) => value,
            "clip-path" or "fill" or "stroke" when value.StartsWith("url(#", StringComparison.Ordinal) &&
                value.EndsWith(')') && FragmentId.IsMatch(value[5..^1]) => value,
            "font-family" when value == "Consolas,monospace" => value,
            "text-anchor" when value is "start" or "middle" or "end" => value,
            "dominant-baseline" when value == "central" => value,
            "vector-effect" when value == "non-scaling-stroke" => value,
            "paint-order" when value == "stroke" => value,
            "patternUnits" when value == "userSpaceOnUse" => value,
            "preserveAspectRatio" when value == "none" => value,
            _ => null,
        };
    }

    private static void Attribute(StringBuilder html, string name, string value) =>
        html.Append(' ').Append(name).Append("=\"").Append(HtmlEncoder.Default.Encode(value)).Append('"');

    private static bool IsHtmlVoid(string tag) => tag is "br" or "col" or "img";

    private static string Resource(string name)
    {
        using var stream = typeof(CalculatorPdfRenderer).Assembly.GetManifestResourceStream("CalculatorPdf." + name)
            ?? throw new InvalidOperationException("缺少计算报告模板资源。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static IEnumerable<string> ResolveExecutables(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.IsPathFullyQualified(configured) && IsSupportedChromium(configured) ? [configured] : [];

        if (!OperatingSystem.IsWindows())
            return new[] { "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/microsoft-edge" }.Where(File.Exists);

        var folders = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(path => path.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase);
        return folders.SelectMany(folder => new[]
        {
            Path.Combine(folder, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(folder, "Microsoft", "Edge", "Application", "msedge.exe"),
        }).Where(IsSupportedChromium);
    }

    private static bool IsSupportedChromium(string executable) =>
        File.Exists(executable) && (!OperatingSystem.IsWindows() || FileVersionInfo.GetVersionInfo(executable).ProductMajorPart >= 131);

    private void Stop(Process process)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            logger.LogWarning("未能结束计算报告 PDF 临时进程，异常类型 {Type}。", error.GetType().Name);
        }
    }
}
