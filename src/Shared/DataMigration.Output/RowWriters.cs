using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace DataMigration.Output;

/// <summary>A flat table written row by row: fixed columns, one value (or null) per column.</summary>
public interface IRowSink : IDisposable
{
    void WriteRow(IReadOnlyList<string?> values);

    int Rows { get; }
}

/// <summary>
/// A flat table as CSV, streamed: UTF-8 with BOM (Excel reads the Danish letters), CRLF, the header
/// first, fields quoted when they need it. The delimiter is the caller's (semicolon for Danish Excel).
/// </summary>
public sealed class CsvRowWriter : IRowSink
{
    private readonly StreamWriter _writer;
    private readonly char _delimiter;
    private readonly int _columns;

    public CsvRowWriter(string path, IReadOnlyList<string> columns, char delimiter = ';')
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        _writer = new StreamWriter(path, false, new UTF8Encoding(true)) { NewLine = "\r\n" };
        _delimiter = delimiter;
        _columns = columns.Count;
        _writer.WriteLine(string.Join(delimiter, columns.Select(c => CsvFile.Quote(c, delimiter))));
    }

    public int Rows { get; private set; }

    public void WriteRow(IReadOnlyList<string?> values)
    {
        if (values.Count != _columns) throw new ArgumentException($"{values.Count} values for {_columns} columns");
        _writer.WriteLine(string.Join(_delimiter, values.Select(v => CsvFile.Quote(v ?? "", _delimiter))));
        Rows++;
    }

    public void Dispose() => _writer.Dispose();
}

/// <summary>
/// A flat table as an Excel workbook with one sheet, streamed row by row (no workbook in memory, so a
/// sheet of many thousand rows is cheap). The header row is frozen. Columns named in
/// <c>numberColumns</c> are numbers when their value parses as one; every other cell is text, so
/// identifiers keep their leading zeros and their length.
/// </summary>
public sealed class XlsxRowWriter : IRowSink
{
    private const int MaxRows = 1_048_575; // Excel's limit, less the header
    private readonly SpreadsheetDocument _document;
    private readonly OpenXmlWriter _writer;
    private readonly bool[] _number;
    private readonly string[] _letters;
    private int _rowIndex = 1;

    public XlsxRowWriter(string path, string sheetName, IReadOnlyList<string> columns, IReadOnlySet<string>? numberColumns = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        _number = [.. columns.Select(c => numberColumns?.Contains(c) == true)];
        _letters = [.. Enumerable.Range(0, columns.Count).Select(ColumnLetters)];

        _document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var workbook = _document.AddWorkbookPart();
        var sheet = workbook.AddNewPart<WorksheetPart>();
        workbook.Workbook = new Workbook(new Sheets(new Sheet
        {
            Name = sheetName.Length > 31 ? sheetName[..31] : sheetName,
            SheetId = 1,
            Id = workbook.GetIdOfPart(sheet),
        }));
        workbook.Workbook.Save();

        _writer = OpenXmlWriter.Create(sheet);
        _writer.WriteStartElement(new Worksheet());
        _writer.WriteElement(new SheetViews(new SheetView(new Pane
        {
            VerticalSplit = 1, TopLeftCell = "A2", ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen,
        }) { WorkbookViewId = 0 }));
        _writer.WriteStartElement(new SheetData());
        WriteCells(columns, header: true);
    }

    public int Rows { get; private set; }

    public void WriteRow(IReadOnlyList<string?> values)
    {
        if (values.Count != _letters.Length) throw new ArgumentException($"{values.Count} values for {_letters.Length} columns");
        if (Rows >= MaxRows) throw new InvalidOperationException($"more than {MaxRows} rows: Excel cannot hold them in one sheet");
        WriteCells(values, header: false);
        Rows++;
    }

    private void WriteCells(IReadOnlyList<string?> values, bool header)
    {
        _writer.WriteStartElement(new Row { RowIndex = (uint)_rowIndex });
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not { Length: > 0 } value) continue;
            var reference = _letters[i] + _rowIndex.ToString(CultureInfo.InvariantCulture);
            if (!header && _number[i] && decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                _writer.WriteElement(new Cell { CellReference = reference, DataType = CellValues.Number, CellValue = new CellValue(value) });
            else
                _writer.WriteElement(new Cell
                {
                    CellReference = reference,
                    DataType = CellValues.InlineString,
                    InlineString = new InlineString(new Text(XmlSafe(value)) { Space = SpaceProcessingModeValues.Preserve }),
                });
        }
        _writer.WriteEndElement();
        _rowIndex++;
    }

    /// <summary>XML cannot carry most control characters; Settl text occasionally has one.</summary>
    private static string XmlSafe(string value) =>
        value.Any(ch => ch < 0x20 && ch is not ('\t' or '\n' or '\r')) ? new string(value.Where(ch => ch >= 0x20 || ch is '\t' or '\n' or '\r').ToArray()) : value;

    internal static string ColumnLetters(int index)
    {
        var letters = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) letters = (char)('A' + (n - 1) % 26) + letters;
        return letters;
    }

    public void Dispose()
    {
        _writer.WriteEndElement(); // SheetData
        _writer.WriteEndElement(); // Worksheet
        _writer.Close();
        _document.Dispose();
    }
}
