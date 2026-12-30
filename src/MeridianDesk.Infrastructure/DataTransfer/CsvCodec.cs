using System.Text;

namespace MeridianDesk.Infrastructure.DataTransfer;

/// <summary>
/// RFC 4180 CSV reader and writer with spreadsheet formula-injection neutralization
/// and lossless round-trip handling for leading zeros, phone numbers, and multi-line text.
/// </summary>
public static class CsvCodec
{
    private static readonly char[] FormulaTriggerChars = ['=', '+', '-', '@', '\t', '\r'];

    /// <summary>
    /// Neutralizes spreadsheet formula injection when exporting text cells to CSV.
    /// </summary>
    public static string EscapeFormulaCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var first = value[0];
        if (Array.IndexOf(FormulaTriggerChars, first) >= 0)
            return "'" + value;

        return value;
    }

    /// <summary>
    /// Reverses the single leading apostrophe inserted by <see cref="EscapeFormulaCell"/> on import.
    /// </summary>
    public static string UnescapeFormulaCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (value.Length >= 2 && value[0] == '\'' && Array.IndexOf(FormulaTriggerChars, value[1]) >= 0)
            return value[1..];

        return value;
    }

    public static string Write(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        char delimiter = ',')
    {
        var sb = new StringBuilder();
        AppendRow(sb, headers, delimiter, neutralizeFormulas: false);
        foreach (var row in rows)
            AppendRow(sb, row, delimiter, neutralizeFormulas: true);
        return sb.ToString();
    }

    public static (IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows) Read(
        string csvContent,
        char? explicitDelimiter = null)
    {
        if (string.IsNullOrEmpty(csvContent))
            return ([], []);

        // Strip UTF-8 BOM if present
        if (csvContent[0] == '\uFEFF')
            csvContent = csvContent[1..];

        var delimiter = explicitDelimiter ?? DetectDelimiter(csvContent);
        var parsedRows = ParseRows(csvContent, delimiter);
        if (parsedRows.Count == 0)
            return ([], []);

        var headers = parsedRows[0].Select(h => h.Trim()).ToList();
        var dataRows = new List<IReadOnlyList<string>>(Math.Max(0, parsedRows.Count - 1));
        for (var i = 1; i < parsedRows.Count; i++)
        {
            var rawRow = parsedRows[i];
            if (rawRow.Count == 1 && string.IsNullOrWhiteSpace(rawRow[0]))
                continue;
            var normalized = rawRow.Select(UnescapeFormulaCell).ToList();
            dataRows.Add(normalized);
        }

        return (headers, dataRows);
    }

    private static void AppendRow(
        StringBuilder sb,
        IReadOnlyList<string?> fields,
        char delimiter,
        bool neutralizeFormulas)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0)
                sb.Append(delimiter);

            var raw = fields[i] ?? string.Empty;
            var cell = neutralizeFormulas ? EscapeFormulaCell(raw) : raw;
            var needsQuotes = cell.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0;
            if (!needsQuotes)
            {
                sb.Append(cell);
            }
            else
            {
                sb.Append('"');
                sb.Append(cell.Replace("\"", "\"\"", StringComparison.Ordinal));
                sb.Append('"');
            }
        }
        sb.Append("\r\n");
    }

    private static char DetectDelimiter(string content)
    {
        var firstLineEnd = content.IndexOfAny(['\r', '\n']);
        var headerLine = firstLineEnd < 0 ? content : content[..firstLineEnd];

        var commas = 0;
        var semicolons = 0;
        var inQuotes = false;
        foreach (var ch in headerLine)
        {
            if (ch == '"')
                inQuotes = !inQuotes;
            else if (!inQuotes)
            {
                if (ch == ',') commas++;
                else if (ch == ';') semicolons++;
            }
        }

        return semicolons > commas ? ';' : ',';
    }

    private static List<List<string>> ParseRows(string content, char delimiter)
    {
        var rows = new List<List<string>>();
        var currentRow = new List<string>();
        var currentField = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < content.Length; i++)
        {
            var ch = content[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        currentField.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    currentField.Append(ch);
                }
            }
            else
            {
                if (ch == '"' && currentField.Length == 0)
                {
                    inQuotes = true;
                }
                else if (ch == delimiter)
                {
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                }
                else if (ch == '\r' || ch == '\n')
                {
                    if (ch == '\r' && i + 1 < content.Length && content[i + 1] == '\n')
                        i++;
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                    rows.Add(currentRow);
                    currentRow = new List<string>();
                }
                else
                {
                    currentField.Append(ch);
                }
            }
        }

        if (currentField.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(currentField.ToString());
            rows.Add(currentRow);
        }

        return rows;
    }
}
