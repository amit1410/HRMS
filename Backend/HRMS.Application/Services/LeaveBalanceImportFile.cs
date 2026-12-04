using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using HRMS.Domain.Entities;

namespace HRMS.Application.Services;

internal static class LeaveBalanceImportFile
{
    private const string ImportSheetName = "Import";
    private const string MasterSheetName = "Master Data";
    private static readonly string[] Headers = ["EmployeeCode", "LeaveTypeCode", "LeavePeriod", "OpeningBalance", "EffectiveDate", "Remarks"];

    internal static byte[] CreateTemplate(IReadOnlyList<LeaveType> types, IReadOnlyList<LeavePeriod> periods)
    {
        using var workbook = new XLWorkbook();
        var import = workbook.AddWorksheet(ImportSheetName);
        var master = workbook.AddWorksheet(MasterSheetName);
        SetHeaders(import, 1, Headers);
        SetHeaders(master, 1, ["LeaveTypeCode", "Leave Type Name"]);
        SetHeaders(master, 4, ["LeavePeriod", "Leave Period Name", "Start Date", "End Date"]);
        SetWidths(import, [19, 20, 19, 20, 18, 44]);
        SetWidths(master, [20, 34, 3, 19, 30, 16, 16]);
        import.SheetView.FreezeRows(1);
        master.SheetView.FreezeRows(1);
        for (var column = 1; column <= 3; column++) import.Column(column).Style.NumberFormat.Format = "@";
        import.Column(4).Style.NumberFormat.Format = "0.000";
        import.Column(5).Style.DateFormat.Format = "yyyy-mm-dd";
        master.Column(6).Style.DateFormat.Format = "yyyy-mm-dd";
        master.Column(7).Style.DateFormat.Format = "yyyy-mm-dd";

        for (var index = 0; index < types.Count; index++)
        {
            master.Cell(index + 2, 1).Value = types[index].Code;
            master.Cell(index + 2, 2).Value = types[index].Name;
        }
        for (var index = 0; index < periods.Count; index++)
        {
            var period = periods[index];
            master.Cell(index + 2, 4).Value = period.Code;
            master.Cell(index + 2, 5).Value = period.Name;
            master.Cell(index + 2, 6).Value = period.StartDate.ToDateTime(TimeOnly.MinValue);
            master.Cell(index + 2, 7).Value = period.EndDate.ToDateTime(TimeOnly.MinValue);
        }

        if (types.Count > 0) AddList(workbook, import, 2, master.Range(2, 1, types.Count + 1, 1), "LeaveTypeCodes");
        if (periods.Count > 0) AddList(workbook, import, 3, master.Range(2, 4, periods.Count + 1, 4), "LeavePeriodCodes");
        if (types.Count == 0 || periods.Count == 0)
        {
            import.Column(8).Width = 45;
            import.Cell("H1").Value = "Required configuration";
            import.Cell("H1").Style.Font.Bold = true;
            import.Range("H2:H3").Style.Alignment.WrapText = true;
            var noteRow = 2;
            if (types.Count == 0)
            {
                const string message = "Add an active Leave Type and download again.";
                master.Cell("B2").Value = message;
                master.Cell("B2").Style.Alignment.WrapText = true;
                master.Row(2).Height = 32;
                import.Cell(noteRow++, 8).Value = message;
            }
            if (periods.Count == 0)
            {
                const string message = "Add an active Leave Period with a unique code and download again.";
                master.Cell("E2").Value = message;
                master.Cell("E2").Style.Alignment.WrapText = true;
                master.Row(2).Height = 43;
                import.Cell(noteRow, 8).Value = message;
            }
            import.Row(2).Height = 32;
            import.Row(3).Height = 32;
        }

        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }

    internal static async Task<ParsedFile> ReadWorkbookAsync(Stream content, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, ct);
        try
        {
            copy.Position = 0;
            using (var archive = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true))
            {
                if (archive.Entries.Count > 2000 || archive.Entries.Sum(entry => entry.Length) > 80L * 1024 * 1024)
                    return new([], "The workbook exceeds the supported size.");
                if (archive.Entries.Any(entry => entry.FullName.StartsWith("xl/externalLinks/", StringComparison.OrdinalIgnoreCase)))
                    return new([], "Remove external workbook links and upload the workbook again.");
            }
            copy.Position = 0;
            using var workbook = new XLWorkbook(copy);
            if (!workbook.Worksheets.TryGetWorksheet(ImportSheetName, out var sheet))
                return new([], "The workbook must contain an Import worksheet. Use the downloaded template.");
            var index = BuildIndex(sheet.Row(1).CellsUsed(XLCellsUsedOptions.Contents)
                .Select(cell => (Text(cell).Trim(), cell.Address.ColumnNumber)));
            if (index is null) return new([], HeaderError("The Import worksheet"));

            var rows = new List<RawRow>();
            foreach (var row in sheet.RowsUsed(XLCellsUsedOptions.Contents))
            {
                ct.ThrowIfCancellationRequested();
                if (row.RowNumber() == 1) continue;
                var cells = Headers.Select(header => index.TryGetValue(header, out var column) ? row.Cell(column) : null).ToArray();
                string Value(int position) => cells[position] is { } cell ? Text(cell, date: position == 4).Trim() : string.Empty;
                var values = Enumerable.Range(0, Headers.Length).Select(Value).ToArray();
                if (values.All(string.IsNullOrWhiteSpace)) continue;
                var formulas = Headers.Where((_, position) => cells[position]?.HasFormula == true).ToArray();
                rows.Add(new(row.RowNumber(), values[0], values[1], values[2], values[3], values[4], cells[5] is null ? null : values[5], formulas));
            }
            return new(rows);
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or XmlException or InvalidDataException or IOException
            or InvalidOperationException or ArgumentException or FormatException or NotSupportedException or OverflowException)
        {
            return new([], "Could not read the XLSX workbook. Open the downloaded template and save it as an .xlsx file before uploading.");
        }
    }

    internal static async Task<ParsedFile> ReadCsvAsync(Stream content, CancellationToken ct)
    {
        using var reader = new StreamReader(content, leaveOpen: true);
        var headerLine = await reader.ReadLineAsync(ct);
        if (headerLine is null) return new([], "The CSV header is missing.");
        var index = BuildIndex(SplitCsv(headerLine).Select((header, column) => (header.Trim(), column)));
        if (index is null) return new([], HeaderError("The CSV file"));

        var rows = new List<RawRow>();
        var line = 1;
        while (await reader.ReadLineAsync(ct) is { } text)
        {
            line++;
            var values = SplitCsv(text);
            string Value(string header) => index.TryGetValue(header, out var column) && column < values.Count
                ? values[column].Trim() : string.Empty;
            rows.Add(new(line, Value(Headers[0]), Value(Headers[1]), Value(Headers[2]), Value(Headers[3]), Value(Headers[4]),
                index.ContainsKey(Headers[5]) ? Value(Headers[5]) : null, []));
        }
        return new(rows);
    }

    private static string HeaderError(string source) =>
        $"{source} must contain one column each for EmployeeCode, LeaveTypeCode, LeavePeriod, OpeningBalance, and EffectiveDate. Remarks is optional.";

    private static Dictionary<string, int>? BuildIndex(IEnumerable<(string Header, int Column)> columns)
    {
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (header, column) in columns)
            if (Headers.Contains(header, StringComparer.OrdinalIgnoreCase) && !index.TryAdd(header, column)) return null;
        return Headers.Take(5).All(index.ContainsKey) ? index : null;
    }

    private static string Text(IXLCell cell, bool date = false)
    {
        if (cell.HasFormula) return "[formula]";
        var value = cell.Value;
        if (date && value.IsDateTime) return value.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static void SetHeaders(IXLWorksheet sheet, int firstColumn, string[] headers)
    {
        for (var index = 0; index < headers.Length; index++) sheet.Cell(1, firstColumn + index).Value = headers[index];
        var style = sheet.Range(1, firstColumn, 1, firstColumn + headers.Length - 1).Style;
        style.Font.Bold = true;
        style.Font.FontColor = XLColor.White;
        style.Fill.BackgroundColor = XLColor.FromHtml("#234261");
    }

    private static void SetWidths(IXLWorksheet sheet, int[] widths)
    {
        for (var index = 0; index < widths.Length; index++) sheet.Column(index + 1).Width = widths[index];
    }

    private static void AddList(XLWorkbook workbook, IXLWorksheet import, int column, IXLRange source, string name)
    {
        workbook.DefinedNames.Add(name, source);
        var validation = import.Range(2, column, XLHelper.MaxRowNumber, column).CreateDataValidation();
        validation.List($"={name}");
        validation.InCellDropdown = true;
        validation.IgnoreBlanks = true;
        validation.ShowErrorMessage = true;
        validation.ErrorTitle = "Select a listed value";
        validation.ErrorMessage = "Choose a value listed on the Master Data sheet.";
    }

    private static List<string> SplitCsv(string line)
    {
        var values = new List<string>();
        var value = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"' && quoted && index + 1 < line.Length && line[index + 1] == '"') { value.Append('"'); index++; }
            else if (character == '"') quoted = !quoted;
            else if (character == ',' && !quoted) { values.Add(value.ToString()); value.Clear(); }
            else value.Append(character);
        }
        values.Add(value.ToString());
        return values;
    }

    internal sealed record ParsedFile(List<RawRow> Rows, string? Error = null);
    internal sealed record RawRow(int RowNumber, string EmployeeCode, string LeaveTypeCode, string LeavePeriod,
        string OpeningBalance, string EffectiveDate, string? Remarks, string[] Formulas);
}
