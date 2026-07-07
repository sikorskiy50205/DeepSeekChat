using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DeepSeekChat.Models;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Serilog;

namespace DeepSeekChat.Services;

/// <summary>
/// Создаёт бинарные Office-файлы (docx/xlsx) в рабочей директории проекта — зеркало
/// <see cref="AttachmentExtractor"/>, только на запись.
///
/// Два инструмента для модели:
///   • create_docx — принимает Markdown, конвертирует в Word (заголовки/списки/таблицы/жирный);
///   • create_xlsx — принимает JSON с листами и строками, пишет книгу через ClosedXML.
///
/// Всё исполняется на сервере: пакеты DocumentFormat.OpenXml и ClosedXML уже подключены
/// (используются для чтения в AttachmentExtractor) и умеют писать без новых зависимостей.
///
/// Защита путей переиспользуется из FileTools (TryResolve + IsPathProtected) — файлы
/// пишутся строго внутри рабочей директории и не в защищённые настройками пути.
/// </summary>
public class DocumentGenerator
{
    // Потолок на объём входных данных (символов markdown / JSON). Защита от того,
    // что модель отправит гигантский аргумент и раздует память при сборке пакета.
    public const int MaxContentChars = 500_000;

    // Определения инструментов, отправляемые в DeepSeek (поле "tools").
    public static List<ToolDefinition> Definitions => new()
    {
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "create_docx",
                Description =
                    "Создаёт документ Word (.docx) в рабочей директории проекта из Markdown-разметки. " +
                    "Поддерживается: заголовки (# … ######), списки (- / * / 1.), таблицы (| a | b |), " +
                    "жирный (**текст**) и курсив (*текст*). Недостающие папки создаются автоматически. " +
                    "Существующий файл перезаписывается. Шрифт, размер и межстрочный интервал можно " +
                    "переопределить; если не указаны — Calibri 11pt, интервал 1.15. " +
                    "Списки — настоящие многоуровневые списки Word (до 9 уровней): вложенность пункта " +
                    "задаётся отступом в 2 пробела на каждый уровень (напр. \"  - вложенный\" — уровень 1). " +
                    "После создания файла пользователь может менять уровень пункта в Word клавишами Tab/Shift+Tab " +
                    "прямо в готовом документе.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new
                        {
                            type = "string",
                            description = "Относительный путь к .docx-файлу от корня проекта (напр. \"Отчёт.docx\")."
                        },
                        content = new
                        {
                            type = "string",
                            description = "Содержимое документа в Markdown. Вложенные пункты списков отмечай отступом " +
                                "в 2 пробела на уровень (2 пробела — уровень 1, 4 — уровень 2 и т.д.)."
                        },
                        font = new
                        {
                            type = "string",
                            description = "Необязательно: название шрифта для всего документа (напр. \"Times New Roman\"). По умолчанию Calibri."
                        },
                        font_size = new
                        {
                            type = "number",
                            description = "Необязательно: размер основного текста в пунктах (6–72). По умолчанию 11. Заголовки масштабируются относительно этого размера."
                        },
                        line_spacing = new
                        {
                            type = "number",
                            description = "Необязательно: множитель межстрочного интервала (0.8–3.0), напр. 1.5 или 2. По умолчанию 1.15."
                        },
                        justify = new
                        {
                            type = "boolean",
                            description = "Необязательно: выравнивать основной текст по ширине. По умолчанию false (как в Word — по левому краю)."
                        },
                        first_line_indent = new
                        {
                            type = "number",
                            description = "Необязательно: отступ красной строки в сантиметрах (0–5), напр. 1.25. По умолчанию 0 (без отступа). Применяется к обычным абзацам."
                        },
                        page_size = new
                        {
                            type = "string",
                            @enum = new[] { "A4", "Letter" },
                            description = "Необязательно: размер страницы. По умолчанию A4."
                        },
                        orientation = new
                        {
                            type = "string",
                            @enum = new[] { "portrait", "landscape" },
                            description = "Необязательно: ориентация страницы. По умолчанию portrait (книжная)."
                        },
                        margin_top_cm = new
                        {
                            type = "number",
                            description = "Необязательно: верхнее поле страницы в сантиметрах (0–10). По умолчанию 2.54 (как в Word)."
                        },
                        margin_bottom_cm = new
                        {
                            type = "number",
                            description = "Необязательно: нижнее поле страницы в сантиметрах (0–10). По умолчанию 2.54."
                        },
                        margin_left_cm = new
                        {
                            type = "number",
                            description = "Необязательно: левое поле страницы в сантиметрах (0–10). По умолчанию 2.54."
                        },
                        margin_right_cm = new
                        {
                            type = "number",
                            description = "Необязательно: правое поле страницы в сантиметрах (0–10). По умолчанию 2.54."
                        }
                    },
                    required = new[] { "path", "content" }
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "create_xlsx",
                Description =
                    "Создаёт книгу Excel (.xlsx) в рабочей директории проекта. Данные передаются массивом листов; " +
                    "каждый лист — имя и строки, строка — массив ячеек. Числа передавай числами (без кавычек), " +
                    "остальное — строками. Первая строка листа оформляется как жирный заголовок. " +
                    "Недостающие папки создаются автоматически. Существующий файл перезаписывается.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new
                        {
                            type = "string",
                            description = "Относительный путь к .xlsx-файлу от корня проекта (напр. \"Данные.xlsx\")."
                        },
                        sheets = new
                        {
                            type = "array",
                            description = "Массив листов книги.",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    name = new { type = "string", description = "Имя листа." },
                                    rows = new
                                    {
                                        type = "array",
                                        description = "Строки листа; каждая строка — массив значений ячеек.",
                                        items = new { type = "array", items = new { } }
                                    }
                                },
                                required = new[] { "rows" }
                            }
                        }
                    },
                    required = new[] { "path", "sheets" }
                }
            }
        }
    };

    // Диспетчер: имя инструмента + JSON-аргументы -> текстовый результат для модели.
    public string Execute(string toolName, string? argumentsJson, string? workingDir,
                          IReadOnlyList<string>? protectedPatterns = null)
    {
        if (string.IsNullOrWhiteSpace(workingDir))
            return "Ошибка: рабочая директория не задана.";

        string? path = null, content = null;
        JsonElement sheetsEl = default;
        var hasSheets = false;
        var docxOptions = new DocxOptions();
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson!);
            var root = doc.RootElement;
            if (root.TryGetProperty("path", out var p)) path = p.GetString();
            if (root.TryGetProperty("content", out var c)) content = c.GetString();
            if (root.TryGetProperty("sheets", out var s))
            {
                // Клонируем — JsonDocument освобождается по выходу из using.
                sheetsEl = s.Clone();
                hasSheets = true;
            }
            docxOptions = DocxOptions.Parse(root);
        }
        catch
        {
            return "Ошибка: не удалось разобрать аргументы инструмента.";
        }

        // Защита от записи в защищённые настройками пути (та же логика, что у write_file).
        var prot = protectedPatterns ?? (IReadOnlyList<string>)Array.Empty<string>();
        if (FileTools.IsPathProtected(path, prot))
            return $"Ошибка: путь \"{path}\" защищён настройками (Настройки → Контекст) — запись запрещена.";

        return toolName switch
        {
            "create_docx" => CreateDocx(workingDir!, path, content, docxOptions),
            "create_xlsx" => CreateXlsx(workingDir!, path, hasSheets ? sheetsEl : (JsonElement?)null),
            _ => $"Ошибка: неизвестный инструмент \"{toolName}\"."
        };
    }

    // ===== DOCX =====

    /// <summary>
    /// Настройки оформления документа. Дефолты повторяют прежнее поведение
    /// (Calibri 11pt, межстрочный 1.15); при желании модель их переопределяет.
    /// </summary>
    public sealed class DocxOptions
    {
        public string FontName = "Calibri";
        public int BodyHalfPt = 22;   // 11pt (в полупунктах, как в OpenXml)
        public int LineTwips = 276;   // 1.15 (240 = одинарный)
        public bool Justify = false;  // выравнивание обычных абзацев по ширине
        public int FirstLineIndentTwips = 0; // красная строка (0 = нет); 1 см = 567 twips

        // Параметры страницы — по умолчанию повторяют то, что Word подставляет
        // сам (профиль "Обычные поля", A4, книжная ориентация).
        public string PageSize = "A4";      // "A4" | "Letter"
        public bool Landscape = false;
        public int MarginTopTwips = 1440;    // 2.54 см (1 дюйм) на каждую сторону — поля Word по умолчанию
        public int MarginBottomTwips = 1440;
        public int MarginLeftTwips = 1440;
        public int MarginRightTwips = 1440;

        // Заголовки масштабируются относительно основного размера — иначе при
        // крупном тексте они сливались бы с обычными абзацами.
        public int HeadingHalfPt(int level) => BodyHalfPt + level switch
        {
            1 => 10, 2 => 6, 3 => 4, 4 => 2, 5 => 1, _ => 0
        };

        public static DocxOptions Parse(JsonElement root)
        {
            var o = new DocxOptions();
            if (root.TryGetProperty("font", out var f) && f.ValueKind == JsonValueKind.String)
            {
                var name = f.GetString();
                if (!string.IsNullOrWhiteSpace(name)) o.FontName = name.Trim();
            }
            if (root.TryGetProperty("font_size", out var fs) &&
                fs.ValueKind == JsonValueKind.Number && fs.TryGetDouble(out var pt))
                o.BodyHalfPt = (int)Math.Round(Math.Clamp(pt, 6, 72) * 2);
            if (root.TryGetProperty("line_spacing", out var ls) &&
                ls.ValueKind == JsonValueKind.Number && ls.TryGetDouble(out var mult))
                o.LineTwips = (int)Math.Round(Math.Clamp(mult, 0.8, 3.0) * 240);
            if (root.TryGetProperty("justify", out var j) &&
                (j.ValueKind == JsonValueKind.True || j.ValueKind == JsonValueKind.False))
                o.Justify = j.GetBoolean();
            if (root.TryGetProperty("first_line_indent", out var fi) &&
                fi.ValueKind == JsonValueKind.Number && fi.TryGetDouble(out var cm))
                o.FirstLineIndentTwips = (int)Math.Round(Math.Clamp(cm, 0, 5) * 567); // 1 см = 567 twips
            if (root.TryGetProperty("page_size", out var ps) && ps.ValueKind == JsonValueKind.String &&
                string.Equals(ps.GetString(), "Letter", StringComparison.OrdinalIgnoreCase))
                o.PageSize = "Letter";
            if (root.TryGetProperty("orientation", out var or) && or.ValueKind == JsonValueKind.String &&
                string.Equals(or.GetString(), "landscape", StringComparison.OrdinalIgnoreCase))
                o.Landscape = true;
            if (TryGetMarginTwips(root, "margin_top_cm", out var mTop)) o.MarginTopTwips = mTop;
            if (TryGetMarginTwips(root, "margin_bottom_cm", out var mBottom)) o.MarginBottomTwips = mBottom;
            if (TryGetMarginTwips(root, "margin_left_cm", out var mLeft)) o.MarginLeftTwips = mLeft;
            if (TryGetMarginTwips(root, "margin_right_cm", out var mRight)) o.MarginRightTwips = mRight;
            return o;
        }

        private static bool TryGetMarginTwips(JsonElement root, string propName, out int twips)
        {
            twips = 0;
            if (root.TryGetProperty(propName, out var el) &&
                el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var cm))
            {
                twips = (int)Math.Round(Math.Clamp(cm, 0, 10) * 567); // 1 см = 567 twips
                return true;
            }
            return false;
        }
    }

    public string CreateDocx(string workingDir, string? relativePath, string? markdown, DocxOptions? options = null)
    {
        options ??= new DocxOptions();
        if (string.IsNullOrWhiteSpace(relativePath))
            return "Ошибка: не указан путь файла.";
        if (!relativePath.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            return "Ошибка: create_docx создаёт только файлы .docx — укажи путь с этим расширением.";

        markdown ??= "";
        if (markdown.Length > MaxContentChars)
            return $"Ошибка: содержимое слишком большое ({markdown.Length} символов), лимит {MaxContentChars}.";

        if (!FileTools.TryResolve(workingDir, relativePath, out var full, out var err))
            return "Ошибка: " + err;

        var existed = File.Exists(full);
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using (var wp = WordprocessingDocument.Create(full, WordprocessingDocumentType.Document))
            {
                var main = wp.AddMainDocumentPart();
                main.Document = new Document(new Body());
                AddStyles(main, options);            // docDefaults (шрифт/размер/ритм) + стили Heading1..6

                var num = new NumberingContext();    // нумерованные/маркированные списки
                var body = main.Document.Body!;
                BuildDocxBody(body, markdown, num, options);
                body.AppendChild(BuildSectionProperties(options)); // размер страницы, поля
                num.Save(main);                      // NumberingDefinitionsPart

                main.Document.Save();
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "DocumentGenerator: не удалось создать docx {Path}", relativePath);
            return "Ошибка создания документа: " + e.Message;
        }

        var size = SafeFileLength(full);
        return $"Файл Word {(existed ? "перезаписан" : "создан")}: {relativePath} ({FormatBytes(size)}).";
    }

    // Построчный разбор Markdown -> элементы тела документа.
    // Пустые строки НЕ порождают пустых абзацев — вертикальный ритм задаётся межабзацным
    // интервалом в docDefaults (см. AddStyles), поэтому лишних провалов больше нет.
    private static void BuildDocxBody(Body body, string markdown, NumberingContext num, DocxOptions options)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int i = 0;
        int? orderedNumId = null; // активный id нумерованного списка (для перезапуска нумерации)

        while (i < lines.Length)
        {
            var trimmed = lines[i].Trim();

            // Пустая строка — просто разделитель в исходнике, в документ ничего не пишем.
            if (trimmed.Length == 0) { orderedNumId = null; i++; continue; }

            // Горизонтальная линия Markdown (---, ***, ___) — визуального разделителя
            // не рисуем, просто пропускаем, иначе в документ попадёт литеральное «---».
            if (Regex.IsMatch(trimmed, @"^([-*_])\1{2,}$")) { orderedNumId = null; i++; continue; }

            // Таблица: блок подряд идущих строк, начинающихся с "|".
            if (trimmed.StartsWith("|") && trimmed.EndsWith("|"))
            {
                orderedNumId = null;
                var tableLines = new List<string>();
                while (i < lines.Length)
                {
                    var t = lines[i].Trim();
                    if (t.StartsWith("|") && t.EndsWith("|")) { tableLines.Add(t); i++; }
                    else break;
                }
                body.AppendChild(BuildTable(tableLines));
                continue;
            }

            // Заголовки: # … ######
            var heading = Regex.Match(trimmed, @"^(#{1,6})\s+(.*)$");
            if (heading.Success)
            {
                orderedNumId = null;
                body.AppendChild(BuildHeading(heading.Groups[2].Value, heading.Groups[1].Value.Length, options));
                i++;
                continue;
            }

            // Маркированный список: - / *  (одиночная звёздочка со следующим пробелом)
            var bullet = Regex.Match(trimmed, @"^[-*]\s+(.*)$");
            if (bullet.Success)
            {
                orderedNumId = null; // подряд идущий нумерованный список начнётся заново
                var level = LeadingIndentLevel(lines[i]);
                body.AppendChild(BuildListItem(bullet.Groups[1].Value, NumberingContext.BulletNumId, level, options));
                i++;
                continue;
            }

            // Нумерованный список: 1. / 1) …
            var numbered = Regex.Match(trimmed, @"^\d+[.)]\s+(.*)$");
            if (numbered.Success)
            {
                // Новый нумерованный блок получает свежий id -> нумерация стартует с 1.
                orderedNumId ??= num.NewOrderedNumId();
                var level = LeadingIndentLevel(lines[i]);
                body.AppendChild(BuildListItem(numbered.Groups[1].Value, orderedNumId.Value, level, options));
                i++;
                continue;
            }

            // Обычный абзац.
            orderedNumId = null;
            body.AppendChild(BuildParagraph(trimmed, options));
            i++;
        }
    }

    // Обычный абзац текста. Выравнивание по ширине и красная строка — только если
    // заданы в options; иначе абзац без своего pPr и наследует дефолты документа (как в Word).
    private static Paragraph BuildParagraph(string text, DocxOptions options)
    {
        var para = new Paragraph();
        if (options.Justify || options.FirstLineIndentTwips > 0)
        {
            // Порядок дочерних элементов pPr важен для схемы: ind идёт перед jc.
            var pPr = new ParagraphProperties();
            if (options.FirstLineIndentTwips > 0)
                pPr.AppendChild(new Indentation { FirstLine = options.FirstLineIndentTwips.ToString() });
            if (options.Justify)
                pPr.AppendChild(new Justification { Val = JustificationValues.Both });
            para.AppendChild(pPr);
        }
        AppendInlineRuns(para, text);
        return para;
    }

    private static Paragraph BuildHeading(string text, int level, DocxOptions options)
    {
        var para = new Paragraph(new ParagraphProperties(
            new ParagraphStyleId { Val = "Heading" + level },
            // Немного «воздуха» до заголовка и меньше — после (как в вебе).
            new SpacingBetweenLines
            { Before = "240", After = "80", Line = options.LineTwips.ToString(), LineRule = LineSpacingRuleValues.Auto }));
        // Прямое форматирование дублирует стиль — чтобы заголовок выглядел корректно
        // даже там, где стиль по имени не применился.
        AppendInlineRuns(para, text, forceBold: true, sizeHalfPt: options.HeadingHalfPt(level));
        return para;
    }

    // Уровень вложенности по отступу перед маркером списка: конвенция для модели —
    // 2 пробела на уровень (таб считается за 2 пробела). Ограничение в 9 уровней (0..8)
    // совпадает с числом уровней, реально описанных в numbering.xml (см. NumberingContext).
    private static int LeadingIndentLevel(string rawLine)
    {
        int cols = 0;
        foreach (var ch in rawLine)
        {
            if (ch == ' ') cols++;
            else if (ch == '\t') cols += 2;
            else break;
        }
        return Math.Min(cols / 2, 8);
    }

    private static Paragraph BuildListItem(string text, int numId, int level, DocxOptions options)
    {
        // Настоящий элемент списка: ссылка на нумерацию (numId) + уровень вложенности.
        // Word сам рисует маркер/номер и делает отступ с висячей строкой для этого уровня,
        // а уровень 0..8 в numbering.xml описан полностью — Tab/Shift+Tab в Word переключают
        // между ними, как в списке, созданном самим Word.
        var para = new Paragraph(new ParagraphProperties(
            new NumberingProperties(
                new NumberingLevelReference { Val = level },
                new NumberingId { Val = numId }),
            // Списки — плотнее обычного текста: меньше интервал между пунктами.
            new SpacingBetweenLines
            { After = "40", Line = options.LineTwips.ToString(), LineRule = LineSpacingRuleValues.Auto }));
        AppendInlineRuns(para, text);
        return para;
    }

    private static Table BuildTable(List<string> tableLines)
    {
        // Сначала разбираем строки данных (пропуская разделитель |---|), чтобы знать
        // число колонок для tblGrid.
        var rows = tableLines
            .Where(r => !Regex.IsMatch(r, @"^\|[\s:\-|]+\|$"))
            .Select(SplitTableRow)
            .ToList();
        var cols = rows.Count > 0 ? rows.Max(r => r.Count) : 1;

        var tbl = new Table();

        // Порядок дочерних элементов важен для валидности схемы OpenXml:
        //   tblPr(tblW -> tblBorders -> tblCellMar) -> tblGrid -> tr*
        // и внутри рамок/полей: top -> left -> bottom -> right (-> insideH -> insideV).
        tbl.AppendChild(new TableProperties(
            new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" },
                new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" },
                new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" },
                new RightBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" }),
            // Внутренние поля ячеек по умолчанию — чтобы текст не липнул к рамкам.
            new TableCellMarginDefault(
                new TopMargin { Width = "60", Type = TableWidthUnitValues.Dxa },
                new TableCellLeftMargin { Width = 100, Type = TableWidthValues.Dxa },
                new BottomMargin { Width = "60", Type = TableWidthUnitValues.Dxa },
                new TableCellRightMargin { Width = 100, Type = TableWidthValues.Dxa })));

        var grid = new TableGrid();
        for (int c = 0; c < cols; c++) grid.AppendChild(new GridColumn());
        tbl.AppendChild(grid);

        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var cells = rows[rowIndex];
            var isHeader = rowIndex == 0;
            var tr = new TableRow();
            if (isHeader) // шапка повторяется на каждой странице при разрыве таблицы
                tr.AppendChild(new TableRowProperties(new TableHeader()));

            for (int c = 0; c < cols; c++)
            {
                var cellText = c < cells.Count ? cells[c] : "";
                // Интервал после в ячейках убираем (docDefaults ставит 160) — иначе строки «пухнут».
                var para = new Paragraph(new ParagraphProperties(
                    new SpacingBetweenLines { After = "0", Line = "240", LineRule = LineSpacingRuleValues.Auto }));
                AppendInlineRuns(para, cellText, forceBold: isHeader);

                // Внутри tcPr: shd должен идти ДО vAlign.
                var cellProps = new TableCellProperties();
                if (isHeader) // мягкая заливка шапки
                    cellProps.AppendChild(new Shading
                    {
                        Val = ShadingPatternValues.Clear,
                        Color = "auto",
                        Fill = "D9E2F3"
                    });
                cellProps.AppendChild(new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Center });
                tr.AppendChild(new TableCell(cellProps, para));
            }
            tbl.AppendChild(tr);
        }
        return tbl;
    }

    private static List<string> SplitTableRow(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("|")) t = t.Substring(1);
        if (t.EndsWith("|")) t = t.Substring(0, t.Length - 1);
        return t.Split('|').Select(c => c.Trim()).ToList();
    }

    // Разбивает строку на Run'ы, обрабатывая **жирный** и *курсив*.
    private static void AppendInlineRuns(Paragraph para, string text,
        bool forceBold = false, int? sizeHalfPt = null)
    {
        // Токенизация: **...** (жирный) и *...* (курсив). Простая жадная схема.
        var rx = new Regex(@"(\*\*(.+?)\*\*|\*(.+?)\*)");
        int pos = 0;
        foreach (Match m in rx.Matches(text))
        {
            if (m.Index > pos)
                para.AppendChild(MakeRun(text.Substring(pos, m.Index - pos), forceBold, false, sizeHalfPt));

            if (m.Groups[2].Success) // **жирный**
                para.AppendChild(MakeRun(m.Groups[2].Value, true, false, sizeHalfPt));
            else                     // *курсив*
                para.AppendChild(MakeRun(m.Groups[3].Value, forceBold, true, sizeHalfPt));

            pos = m.Index + m.Length;
        }
        if (pos < text.Length)
            para.AppendChild(MakeRun(text.Substring(pos), forceBold, false, sizeHalfPt));

        // Пустая строка после разметки — гарантируем хотя бы один Run.
        if (!para.Elements<Run>().Any())
            para.AppendChild(MakeRun("", forceBold, false, sizeHalfPt));
    }

    private static Run MakeRun(string text, bool bold, bool italic, int? sizeHalfPt)
    {
        var props = new RunProperties();
        if (bold) props.AppendChild(new Bold());
        if (italic) props.AppendChild(new Italic());
        if (sizeHalfPt.HasValue)
        {
            props.AppendChild(new FontSize { Val = sizeHalfPt.Value.ToString() });
            props.AppendChild(new FontSizeComplexScript { Val = sizeHalfPt.Value.ToString() });
        }

        var run = new Run();
        if (props.HasChildren) run.AppendChild(props);
        run.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        return run;
    }

    // Глобальные стили документа:
    //  • docDefaults — шрифт Calibri 11pt, межстрочный 1.15 и интервал 8pt после абзаца.
    //    Это и есть «вертикальный ритм», из-за отсутствия которого раньше было либо тесно,
    //    либо (из-за пустых абзацев) слишком пусто.
    //  • Heading1..6 — настоящие стили заголовков (панель навигации, оглавление).
    private static void AddStyles(MainDocumentPart main, DocxOptions options)
    {
        var part = main.AddNewPart<StyleDefinitionsPart>();
        var styles = new Styles();
        var body = options.BodyHalfPt.ToString();
        var line = options.LineTwips.ToString();

        styles.AppendChild(new DocDefaults(
            new RunPropertiesDefault(new RunPropertiesBaseStyle(
                new RunFonts { Ascii = options.FontName, HighAnsi = options.FontName, ComplexScript = options.FontName },
                new FontSize { Val = body },
                new FontSizeComplexScript { Val = body })),
            new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(
                new SpacingBetweenLines { After = "160", Line = line, LineRule = LineSpacingRuleValues.Auto }))));

        for (int level = 1; level <= 6; level++)
        {
            var sizeHalfPt = options.HeadingHalfPt(level);
            styles.AppendChild(new Style(
                new StyleName { Val = "heading " + level },
                new BasedOn { Val = "Normal" },
                new NextParagraphStyle { Val = "Normal" },
                new StyleParagraphProperties(new OutlineLevel { Val = level - 1 }),
                new StyleRunProperties(
                    new Bold(),
                    new FontSize { Val = sizeHalfPt.ToString() },
                    new FontSizeComplexScript { Val = sizeHalfPt.ToString() }))
            {
                Type = StyleValues.Paragraph,
                StyleId = "Heading" + level,
                PrimaryStyle = new PrimaryStyle()
            });
        }
        part.Styles = styles;
        part.Styles.Save();
    }

    /// <summary>
    /// Собирает numbering.xml для настоящих списков Word. Два «шаблона» (abstractNum):
    /// маркированный (•) и нумерованный (1., 2., …). Маркированные пункты используют один
    /// общий экземпляр (numId=1), а каждый нумерованный блок получает свой экземпляр с
    /// перезапуском счётчика — иначе сквозная нумерация шла бы через весь документ.
    /// </summary>
    private sealed class NumberingContext
    {
        public const int BulletNumId = 1;
        private const int BulletAbstractId = 0;
        private const int DecimalAbstractId = 1;

        private readonly List<NumberingInstance> _instances = new();
        private int _nextNumId = 2; // 1 занят маркированным списком

        public NumberingContext()
        {
            _instances.Add(new NumberingInstance(new AbstractNumId { Val = BulletAbstractId })
            { NumberID = BulletNumId });
        }

        // Новый нумерованный список: свежий numId с перезапуском нумерации с 1.
        public int NewOrderedNumId()
        {
            var id = _nextNumId++;
            _instances.Add(new NumberingInstance(
                new AbstractNumId { Val = DecimalAbstractId },
                new LevelOverride(new StartOverrideNumberingValue { Val = 1 }) { LevelIndex = 0 })
            { NumberID = id });
            return id;
        }

        public void Save(MainDocumentPart main)
        {
            var numbering = new Numbering();
            // Порядок важен для валидности: сначала все abstractNum, затем экземпляры.
            numbering.AppendChild(BulletAbstract());
            numbering.AppendChild(DecimalAbstract());
            foreach (var inst in _instances) numbering.AppendChild(inst);

            var part = main.AddNewPart<NumberingDefinitionsPart>();
            part.Numbering = numbering;
            part.Numbering.Save();
        }

        // «•» / «○» / «▪» без навязанного шрифта Symbol/Wingdings — рисуются шрифтом
        // текста (Calibri), т.е. закрашенным кружком/окружностью/квадратом, а не
        // тофу-квадратом, как бывает при использовании символьных шрифтов не из набора.
        private static readonly string[] BulletSymbols = { "•", "○", "▪" };

        // 9 полноценных уровней (0..8) с MultiLevelType=hybridMultilevel — именно это
        // и делает список «настоящим» многоуровневым в глазах Word: только тогда
        // Tab/Shift+Tab на пункте списка меняют его уровень вложенности, а не просто
        // вставляют символ табуляции. Без этого (один уровень 0) Word не даёт Tab
        // сработать — списку буквально некуда «понижаться».
        private static AbstractNum BulletAbstract()
        {
            var children = new List<OpenXmlElement> { new MultiLevelType { Val = MultiLevelValues.HybridMultilevel } };
            for (int lvl = 0; lvl < 9; lvl++)
            {
                var indent = 720 * (lvl + 1);
                children.Add(new Level(
                    new NumberingFormat { Val = NumberFormatValues.Bullet },
                    new LevelText { Val = BulletSymbols[lvl % BulletSymbols.Length] },
                    new PreviousParagraphProperties(new Indentation { Left = indent.ToString(), Hanging = "360" }))
                { LevelIndex = lvl });
            }
            return new AbstractNum(children) { AbstractNumberId = BulletAbstractId };
        }

        // Уровни циклически чередуют форматы 1./a)/i) — как в стандартном многоуровневом
        // нумерованном списке Word (галерея "1) a) i)"), а не «вложенную» нумерацию вида 1.1.1.
        private static readonly (NumberFormatValues Format, string Text)[] DecimalCycle =
        {
            (NumberFormatValues.Decimal, "%1."),
            (NumberFormatValues.LowerLetter, "%2)"),
            (NumberFormatValues.LowerRoman, "%3)"),
        };

        private static AbstractNum DecimalAbstract()
        {
            var children = new List<OpenXmlElement> { new MultiLevelType { Val = MultiLevelValues.HybridMultilevel } };
            for (int lvl = 0; lvl < 9; lvl++)
            {
                var (fmt, text) = DecimalCycle[lvl % DecimalCycle.Length];
                var indent = 720 * (lvl + 1);
                children.Add(new Level(
                    new StartNumberingValue { Val = 1 },
                    new NumberingFormat { Val = fmt },
                    new LevelText { Val = text },
                    new PreviousParagraphProperties(new Indentation { Left = indent.ToString(), Hanging = "360" }))
                { LevelIndex = lvl });
            }
            return new AbstractNum(children) { AbstractNumberId = DecimalAbstractId };
        }
    }

    // Размеры страницы в twips с учётом ориентации. Явно задаём A4/поля вместо того, чтобы
    // полагаться на региональные настройки Word на конкретном компьютере (иначе документ
    // может открыться с Letter вместо A4).
    private static (uint Width, uint Height) PageDimensionsTwips(DocxOptions options)
    {
        var (width, height) = string.Equals(options.PageSize, "Letter", StringComparison.OrdinalIgnoreCase)
            ? (12240u, 15840u)
            : (11906u, 16838u); // A4
        return options.Landscape ? (height, width) : (width, height);
    }

    private static SectionProperties BuildSectionProperties(DocxOptions options)
    {
        var (width, height) = PageDimensionsTwips(options);
        var pageSize = new PageSize { Width = width, Height = height };
        if (options.Landscape) pageSize.Orient = PageOrientationValues.Landscape;

        return new SectionProperties(
            pageSize,
            new PageMargin
            {
                Top = options.MarginTopTwips,
                Bottom = options.MarginBottomTwips,
                Left = (uint)options.MarginLeftTwips,
                Right = (uint)options.MarginRightTwips
            });
    }

    // ===== XLSX =====

    public string CreateXlsx(string workingDir, string? relativePath, JsonElement? sheets)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return "Ошибка: не указан путь файла.";
        if (!relativePath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return "Ошибка: create_xlsx создаёт только файлы .xlsx — укажи путь с этим расширением.";
        if (sheets is not { ValueKind: JsonValueKind.Array } sheetsArr || sheetsArr.GetArrayLength() == 0)
            return "Ошибка: параметр sheets должен быть непустым массивом листов.";

        if (!FileTools.TryResolve(workingDir, relativePath, out var full, out var err))
            return "Ошибка: " + err;

        var existed = File.Exists(full);
        var totalCells = 0;
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var wb = new XLWorkbook();
            var sheetIndex = 0;
            foreach (var sheet in sheetsArr.EnumerateArray())
            {
                sheetIndex++;
                var name = sheet.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()! : "Лист" + sheetIndex;
                var ws = wb.Worksheets.Add(SanitizeSheetName(name, sheetIndex));

                if (sheet.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
                {
                    int r = 1;
                    foreach (var row in rows.EnumerateArray())
                    {
                        if (row.ValueKind != JsonValueKind.Array) { r++; continue; }
                        int c = 1;
                        foreach (var cell in row.EnumerateArray())
                        {
                            SetCell(ws.Cell(r, c), cell);
                            totalCells++;
                            c++;
                        }
                        if (r == 1) ws.Row(1).Style.Font.Bold = true; // жирная шапка
                        r++;
                    }
                    if (r > 1) ws.Columns().AdjustToContents();
                }
            }
            wb.SaveAs(full);
        }
        catch (Exception e)
        {
            Log.Warning(e, "DocumentGenerator: не удалось создать xlsx {Path}", relativePath);
            return "Ошибка создания книги: " + e.Message;
        }

        var size = SafeFileLength(full);
        return $"Файл Excel {(existed ? "перезаписан" : "создан")}: {relativePath} " +
               $"(листов: {sheetsArr.GetArrayLength()}, ячеек: {totalCells}, {FormatBytes(size)}).";
    }

    private static void SetCell(IXLCell cell, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var l)) cell.Value = l;
                else if (value.TryGetDouble(out var d)) cell.Value = d;
                else cell.Value = value.GetRawText();
                break;
            case JsonValueKind.True: cell.Value = true; break;
            case JsonValueKind.False: cell.Value = false; break;
            case JsonValueKind.Null: break; // пустая ячейка
            case JsonValueKind.String: cell.Value = value.GetString(); break;
            default: cell.Value = value.GetRawText(); break; // массив/объект — как текст
        }
    }

    // Имя листа Excel: ≤31 символа, без символов []:*?/\ , не пустое.
    private static string SanitizeSheetName(string name, int index)
    {
        var cleaned = Regex.Replace(name, @"[\[\]:*?/\\]", " ").Trim();
        if (cleaned.Length == 0) cleaned = "Лист" + index;
        if (cleaned.Length > 31) cleaned = cleaned.Substring(0, 31);
        return cleaned;
    }

    // ===== Общее =====

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} МБ";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.#} КБ";
        return $"{bytes} Б";
    }
}
