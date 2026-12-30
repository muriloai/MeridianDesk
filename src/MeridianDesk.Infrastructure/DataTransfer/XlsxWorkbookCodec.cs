using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MeridianDesk.Infrastructure.DataTransfer;

public sealed record XlsxSheetData(
    string Name,
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string?>> Rows);

/// <summary>
/// Zero-dependency OOXML (.xlsx) workbook reader and writer.
/// Writes every cell as literal inline string (t="inlineStr") so leading zeros,
/// long numeric identifiers, phone numbers, and text starting with '=' are never
/// converted to scientific notation or evaluated as formulas.
/// Reads workbooks strictly without executing formulas, macros, or external XML entities.
/// </summary>
public static class XlsxWorkbookCodec
{
    private const int MaxArchiveEntries = 64;
    private const long MaxTotalUncompressedBytes = 50L * 1024 * 1024;
    private const int MaxCellsPerSheet = 250_000;

    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace XmlNs = XNamespace.Xml;

    public static void WriteWorkbook(string outputPath, IReadOnlyList<XlsxSheetData> sheets)
    {
        if (sheets.Count == 0)
            throw new ArgumentException("Workbook must contain at least one sheet.", nameof(sheets));

        var fullPath = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteXmlEntry(zip, "[Content_Types].xml", BuildContentTypes(sheets.Count));
                WriteXmlEntry(zip, "_rels/.rels", BuildRootRels());
                WriteXmlEntry(zip, "xl/workbook.xml", BuildWorkbookXml(sheets));
                WriteXmlEntry(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(sheets.Count));
                WriteXmlEntry(zip, "xl/styles.xml", BuildStylesXml());

                for (var i = 0; i < sheets.Count; i++)
                {
                    WriteXmlEntry(zip, $"xl/worksheets/sheet{i + 1}.xml", BuildSheetXml(sheets[i]));
                }
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public static IReadOnlyList<XlsxSheetData> ReadWorkbook(string inputPath)
    {
        using var fs = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        if (zip.Entries.Count > MaxArchiveEntries)
            throw new InvalidDataException($"Excel workbook exceeds maximum allowed archive entries ({MaxArchiveEntries}).");

        long totalUncompressed = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.Contains("vbaProject", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Macro-enabled Excel workbooks are not accepted.");
            totalUncompressed += Math.Max(0, entry.Length);
            if (totalUncompressed > MaxTotalUncompressedBytes)
                throw new InvalidDataException("Excel workbook exceeds the maximum safe uncompressed size.");
        }

        var sharedStrings = ReadSharedStrings(zip);
        var workbookEntry = zip.GetEntry("xl/workbook.xml")
            ?? throw new InvalidDataException("Invalid .xlsx file: missing xl/workbook.xml.");
        var workbookDoc = ReadXmlSafe(workbookEntry);

        var relsMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var workbookRelsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
        if (workbookRelsEntry is not null)
        {
            var relsDoc = ReadXmlSafe(workbookRelsEntry);
            foreach (var rel in relsDoc.Root?.Elements(PkgRelNs + "Relationship") ?? [])
            {
                var id = rel.Attribute("Id")?.Value;
                var target = rel.Attribute("Target")?.Value;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
                    relsMap[id] = target.TrimStart('/');
            }
        }

        var result = new List<XlsxSheetData>();
        var sheetIndex = 0;
        foreach (var sheetEl in workbookDoc.Descendants(MainNs + "sheet"))
        {
            sheetIndex++;
            var name = sheetEl.Attribute("name")?.Value ?? $"Sheet{sheetIndex}";
            var relId = sheetEl.Attribute(RelNs + "id")?.Value;
            string entryPath;
            if (!string.IsNullOrWhiteSpace(relId) && relsMap.TryGetValue(relId, out var target))
            {
                entryPath = target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase) ? target : "xl/" + target;
            }
            else
            {
                entryPath = $"xl/worksheets/sheet{sheetIndex}.xml";
            }

            var sheetEntry = zip.GetEntry(entryPath)
                ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, entryPath, StringComparison.OrdinalIgnoreCase));
            if (sheetEntry is null)
                continue;

            var (headers, rows) = ReadSheet(sheetEntry, sharedStrings);
            result.Add(new XlsxSheetData(name, headers, rows));
        }

        return result;
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
            return list;

        var doc = ReadXmlSafe(entry);
        foreach (var si in doc.Descendants(MainNs + "si"))
        {
            var text = string.Concat(si.Descendants(MainNs + "t").Select(t => t.Value));
            list.Add(text);
        }
        return list;
    }

    private static (IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string?>> Rows) ReadSheet(
        ZipArchiveEntry entry,
        IReadOnlyList<string> sharedStrings)
    {
        var doc = ReadXmlSafe(entry);
        var parsedRows = new List<List<string?>>();
        var cellCount = 0;

        foreach (var rowEl in doc.Descendants(MainNs + "row"))
        {
            var rowCells = new List<string?>();
            foreach (var cellEl in rowEl.Elements(MainNs + "c"))
            {
                cellCount++;
                if (cellCount > MaxCellsPerSheet)
                    throw new InvalidDataException($"Excel worksheet exceeds maximum allowed cell count ({MaxCellsPerSheet}).");

                var refAttr = cellEl.Attribute("r")?.Value;
                var colIndex = string.IsNullOrWhiteSpace(refAttr) ? rowCells.Count : ParseColumnIndex(refAttr);
                while (rowCells.Count <= colIndex)
                    rowCells.Add(string.Empty);

                rowCells[colIndex] = ExtractCellValue(cellEl, sharedStrings);
            }

            if (rowCells.Count > 0 && rowCells.Any(c => !string.IsNullOrWhiteSpace(c)))
                parsedRows.Add(rowCells);
        }

        if (parsedRows.Count == 0)
            return ([], []);

        var headers = parsedRows[0].Select(h => (h ?? string.Empty).Trim()).ToList();
        var dataRows = parsedRows.Skip(1).Select(r => (IReadOnlyList<string?>)r).ToList();
        return (headers, dataRows);
    }

    private static string ExtractCellValue(XElement cellEl, IReadOnlyList<string> sharedStrings)
    {
        var type = cellEl.Attribute("t")?.Value ?? string.Empty;
        if (string.Equals(type, "inlineStr", StringComparison.Ordinal))
        {
            var isEl = cellEl.Element(MainNs + "is");
            return isEl is null ? string.Empty : string.Concat(isEl.Descendants(MainNs + "t").Select(t => t.Value));
        }

        // Never evaluate <f> formula nodes; only read literal cached <v> value if present.
        var value = cellEl.Element(MainNs + "v")?.Value ?? string.Empty;
        if (string.Equals(type, "s", StringComparison.Ordinal))
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) &&
                idx >= 0 && idx < sharedStrings.Count)
                return sharedStrings[idx];
            return string.Empty;
        }

        if (string.Equals(type, "b", StringComparison.Ordinal))
            return value == "1" ? "true" : "false";

        return value;
    }

    private static XDocument ReadXmlSafe(ZipArchiveEntry entry)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxTotalUncompressedBytes
        };

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private static void WriteXmlEntry(ZipArchive zip, string path, XDocument document)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        document.Save(writer, SaveOptions.DisableFormatting);
    }

    private static XDocument BuildContentTypes(int sheetCount)
    {
        var root = new XElement(ContentTypesNs + "Types",
            new XElement(ContentTypesNs + "Default",
                new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(ContentTypesNs + "Default",
                new XAttribute("Extension", "xml"),
                new XAttribute("ContentType", "application/xml")),
            new XElement(ContentTypesNs + "Override",
                new XAttribute("PartName", "/xl/workbook.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
            new XElement(ContentTypesNs + "Override",
                new XAttribute("PartName", "/xl/styles.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")));

        for (var i = 1; i <= sheetCount; i++)
        {
            root.Add(new XElement(ContentTypesNs + "Override",
                new XAttribute("PartName", $"/xl/worksheets/sheet{i}.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));
        }

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root);
    }

    private static XDocument BuildRootRels() =>
        new(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(PkgRelNs + "Relationships",
                new XElement(PkgRelNs + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                    new XAttribute("Target", "xl/workbook.xml"))));

    private static XDocument BuildWorkbookXml(IReadOnlyList<XlsxSheetData> sheets)
    {
        var sheetsEl = new XElement(MainNs + "sheets");
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < sheets.Count; i++)
        {
            var safeName = SanitizeSheetName(sheets[i].Name, i + 1, usedNames);
            sheetsEl.Add(new XElement(MainNs + "sheet",
                new XAttribute("name", safeName),
                new XAttribute("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture)),
                new XAttribute(RelNs + "id", $"rId{i + 1}")));
        }

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "workbook",
                new XAttribute(XNamespace.Xmlns + "r", RelNs.NamespaceName),
                sheetsEl));
    }

    private static XDocument BuildWorkbookRels(int sheetCount)
    {
        var rels = new XElement(PkgRelNs + "Relationships");
        for (var i = 1; i <= sheetCount; i++)
        {
            rels.Add(new XElement(PkgRelNs + "Relationship",
                new XAttribute("Id", $"rId{i}"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                new XAttribute("Target", $"worksheets/sheet{i}.xml")));
        }

        rels.Add(new XElement(PkgRelNs + "Relationship",
            new XAttribute("Id", $"rId{sheetCount + 1}"),
            new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"),
            new XAttribute("Target", "styles.xml")));

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), rels);
    }

    private static XDocument BuildStylesXml() =>
        new(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "styleSheet",
                new XElement(MainNs + "fonts", new XAttribute("count", "1"),
                    new XElement(MainNs + "font")),
                new XElement(MainNs + "fills", new XAttribute("count", "1"),
                    new XElement(MainNs + "fill")),
                new XElement(MainNs + "borders", new XAttribute("count", "1"),
                    new XElement(MainNs + "border")),
                new XElement(MainNs + "cellXfs", new XAttribute("count", "1"),
                    new XElement(MainNs + "xf",
                        new XAttribute("numFmtId", "49"),
                        new XAttribute("fontId", "0"),
                        new XAttribute("fillId", "0"),
                        new XAttribute("borderId", "0")))));

    private static XDocument BuildSheetXml(XlsxSheetData sheet)
    {
        var sheetData = new XElement(MainNs + "sheetData");
        sheetData.Add(BuildRowElement(1, sheet.Headers));

        for (var r = 0; r < sheet.Rows.Count; r++)
            sheetData.Add(BuildRowElement(r + 2, sheet.Rows[r]));

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "worksheet", sheetData));
    }

    private static XElement BuildRowElement(int rowNumber, IReadOnlyList<string?> cells)
    {
        var rowEl = new XElement(MainNs + "row", new XAttribute("r", rowNumber.ToString(CultureInfo.InvariantCulture)));
        for (var c = 0; c < cells.Count; c++)
        {
            var value = SanitizeXmlChars(cells[c] ?? string.Empty);
            var cellRef = $"{ToColumnLetters(c)}{rowNumber}";
            var tEl = new XElement(MainNs + "t", value);
            if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value.Contains('\n')))
                tEl.SetAttributeValue(XmlNs + "space", "preserve");

            rowEl.Add(new XElement(MainNs + "c",
                new XAttribute("r", cellRef),
                new XAttribute("t", "inlineStr"),
                new XAttribute("s", "0"),
                new XElement(MainNs + "is", tEl)));
        }
        return rowEl;
    }

    private static string SanitizeXmlChars(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (XmlConvert.IsXmlChar(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string SanitizeSheetName(string raw, int index, HashSet<string> used)
    {
        var invalid = new[] { '\\', '/', '?', '*', '[', ']', ':' };
        var cleaned = new string((raw ?? $"Sheet{index}").Where(c => Array.IndexOf(invalid, c) < 0).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = $"Sheet{index}";
        if (cleaned.Length > 31)
            cleaned = cleaned[..31];

        var candidate = cleaned;
        var suffix = 2;
        while (!used.Add(candidate))
        {
            var tag = $"_{suffix++}";
            candidate = (cleaned.Length + tag.Length > 31 ? cleaned[..(31 - tag.Length)] : cleaned) + tag;
        }
        return candidate;
    }

    private static string ToColumnLetters(int zeroBasedColumn)
    {
        var n = zeroBasedColumn + 1;
        var chars = new Stack<char>();
        while (n > 0)
        {
            n--;
            chars.Push((char)('A' + (n % 26)));
            n /= 26;
        }
        return new string(chars.ToArray());
    }

    private static int ParseColumnIndex(string cellRef)
    {
        var col = 0;
        foreach (var ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z')
                col = col * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z')
                col = col * 26 + (ch - 'a' + 1);
            else
                break;
        }
        return Math.Max(0, col - 1);
    }
}
