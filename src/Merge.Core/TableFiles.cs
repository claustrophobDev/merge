using System.Globalization;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using CsvHelper;
using DocumentFormat.OpenXml.Packaging;

namespace Merge.Core;

public sealed record TableFileOptions(bool HasHeader = true, string Delimiter = ";", string Encoding = "UTF-8",
    string? Sheet = null);

public static class TableFiles
{
    public const string AutoDelimiter = "Авто";
    private static readonly string[] Delimiters = [";", ",", "\t", "|"];
    public static IReadOnlyList<string> EncodingNames { get; } = ["UTF-8", "UTF-8 BOM", "Windows-1251", "UTF-16 LE"];

    static TableFiles() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static bool IsSupported(string path) => Extension(path) is ".xlsx" or ".csv" or ".json";

    public static string[] ReadSheets(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var document = SpreadsheetDocument.Open(path, false);
        var sheets = document.WorkbookPart?.Workbook.Sheets;
        if (sheets is null)
            throw new InvalidDataException("Книга Excel не содержит листов.");

        return sheets.Elements<DocumentFormat.OpenXml.Spreadsheet.Sheet>()
            .Where(sheet => sheet.Id?.Value is { } id && document.WorkbookPart!.GetPartById(id) is WorksheetPart)
            .Select(sheet => sheet.Name?.Value ?? "").ToArray();
    }

    public static async Task<TableData> ReadAsync(string path, TableFileOptions options, CancellationToken token = default,
        IProgress<WorkProgress>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        progress?.Report(new("Чтение файла"));
        return Extension(path) switch
        {
            ".xlsx" => ReadExcel(path, options, token, progress),
            ".csv" => await ReadCsvAsync(path, options, token, progress).ConfigureAwait(false),
            ".json" => await ReadJsonAsync(path, options, token, progress).ConfigureAwait(false),
            _ => throw new InvalidDataException("Поддерживаются XLSX, CSV и JSON.")
        };
    }

    public static async Task WriteAsync(string path, TableData table, TableFileOptions options, bool overwrite = false,
        CancellationToken token = default, IProgress<WorkProgress>? progress = null)
    {
        var target = Path.GetFullPath(path);
        var extension = Extension(target);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".merge-{Guid.NewGuid():N}{extension}");
        try
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new("Подготовка экспорта"));
            switch (extension)
            {
                case ".xlsx":
                    WriteExcel(temporary, table, options, token, progress);
                    break;
                case ".csv":
                    WriteCsv(temporary, table, options, token, progress);
                    break;
                case ".json":
                    await WriteJsonAsync(temporary, table, options, token, progress).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidDataException("Выберите формат XLSX, CSV или JSON.");
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string Extension(string path) => Path.GetExtension(path).ToLowerInvariant();

    private static async Task<TableData> ReadCsvAsync(string path, TableFileOptions options, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        var encoding = options.Encoding == "UTF-8" ? GetEncoding("UTF-8 BOM") : GetEncoding(options.Encoding);
        using var reader = new StreamReader(path, encoding, detectEncodingFromByteOrderMarks: false);
        using var csv = CsvReader.Create(reader, new()
        {
            Separator = options.Delimiter == AutoDelimiter ? null : ParseDelimiter(options.Delimiter),
            HasHeader = options.HasHeader,
            SkipEmptyLines = false,
            MalformedData = CsvMalformedDataHandling.Throw
        });

        var table = new TableBuilder();
        try
        {
            if (options.HasHeader)
            {
                await csv.ReadHeaderAsync(token).ConfigureAwait(false);
                table.AddHeaders(csv.Headers.Cast<object?>().ToArray(), token);
            }
            while (await csv.ReadAsync(token).ConfigureAwait(false))
            {
                ReportRow(progress, "Чтение CSV", table.Count, null, token);
                var row = new object?[csv.FieldCount];
                for (var i = 0; i < row.Length; i++)
                    row[i] = csv.GetString(i);
                table.Add(row);
            }
        }
        catch (CsvFormatException error)
        {
            throw new InvalidDataException($"Некорректный CSV в строке {error.LineNumber}.", error);
        }
        return table.Build(token);
    }

    private static TableData ReadExcel(string path, TableFileOptions options, CancellationToken token, IProgress<WorkProgress>? progress)
    {
        using var workbook = new XLWorkbook(path);
        token.ThrowIfCancellationRequested();
        var sheet = options.Sheet is null ? workbook.Worksheets.FirstOrDefault() : workbook.Worksheet(options.Sheet);
        if (sheet is null)
            throw new InvalidDataException("Книга Excel не содержит доступных листов.");

        var range = sheet.RangeUsed(XLCellsUsedOptions.Contents);
        if (range is null)
            return new([], []);

        var table = new TableBuilder();
        var rowCount = range.RowCount();
        for (var rowNumber = 1; rowNumber <= rowCount; rowNumber++)
        {
            ReportRow(progress, "Чтение листа", rowNumber - 1, rowCount, token);
            var values = new object?[range.ColumnCount()];
            for (var column = 0; column < values.Length; column++)
            {
                var cell = range.Cell(rowNumber, column + 1);
                var value = cell.HasFormula ? cell.CachedValue : cell.Value;
                values[column] = value.Type switch
                {
                    XLDataType.Blank => null,
                    XLDataType.Boolean => value.GetBoolean(),
                    XLDataType.Number => ExcelNumber(cell, value.GetNumber()),
                    XLDataType.Text => value.GetText(),
                    XLDataType.DateTime => value.GetDateTime(),
                    XLDataType.TimeSpan => value.GetTimeSpan(),
                    _ => value.ToString(CultureInfo.InvariantCulture)
                };
            }

            if (options.HasHeader && rowNumber == 1)
                table.AddHeaders(values, token);
            else
                table.Add(values);
        }

        return table.Build(token);
    }

    private static object ExcelNumber(IXLCell cell, double value)
    {
        if (value >= 0 && double.IsInteger(value) && !string.IsNullOrEmpty(cell.Style.NumberFormat.Format))
        {
            var format = cell.Style.NumberFormat.Format.Split(';', 2)[0];
            // Маска вида 000000 задаёт отображаемое значение артикула.
            if (format.Length > 1 && format.All(character => character == '0'))
                return value.ToString(format, CultureInfo.InvariantCulture);
        }

        return value;
    }

    private static async Task<TableData> ReadJsonAsync(string path, TableFileOptions options, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        using var stream = File.OpenRead(path);
        var table = new TableBuilder();
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        JsonValueKind? rowKind = null;
        await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: token)
                           .ConfigureAwait(false))
        {
            ReportRow(progress, "Чтение JSON", table.Count, null, token);
            rowKind ??= item.ValueKind;
            if (item.ValueKind != rowKind || rowKind is not (JsonValueKind.Object or JsonValueKind.Array))
                throw new InvalidDataException("JSON должен содержать массив объектов или массив строк-списков одного вида.");

            if (item.ValueKind == JsonValueKind.Array)
            {
                var row = item.EnumerateArray().Select(JsonValue).ToArray();
                if (options.HasHeader && table.Columns.Count == 0 && table.Count == 0)
                {
                    table.AddHeaders(row, token);
                    options = options with { HasHeader = false };
                }
                else
                    table.Add(row);
                continue;
            }

            var values = new object?[indexes.Count];
            foreach (var property in item.EnumerateObject())
            {
                if (!indexes.TryGetValue(property.Name, out var index))
                {
                    index = indexes.Count;
                    indexes.Add(property.Name, index);
                    table.Columns.Add(TableData.UniqueName(property.Name, index, used));
                    if (index >= values.Length)
                        Array.Resize(ref values, Math.Max(4, values.Length * 2));
                }
                values[index] = JsonValue(property.Value);
            }
            if (values.Length != indexes.Count)
                Array.Resize(ref values, indexes.Count);
            table.Add(values);
        }

        return table.Build(token);
    }

    private static object? JsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
        _ => value.Clone()
    };

    private static void WriteCsv(string path, TableData table, TableFileOptions options, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        using var writer = new StreamWriter(path, false, GetEncoding(options.Encoding));
        using var csv = CsvWriter.Create(writer, new()
        {
            Separator = ParseDelimiter(options.Delimiter)
        });

        if (options.HasHeader)
        {
            foreach (var name in table.Columns)
                csv.WriteField(name);
            csv.EndRecord();
        }

        for (var i = 0; i < table.Rows.Count; i++)
        {
            ReportRow(progress, "Запись CSV", i, table.Rows.Count, token);
            foreach (var value in table.Rows[i])
                csv.WriteField(TableData.Display(value));
            csv.EndRecord();
        }
    }

    private static void WriteExcel(string path, TableData table, TableFileOptions options, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        var firstDataRow = options.HasHeader ? 2 : 1;
        if (table.Rows.Count > 1_048_577 - firstDataRow || table.Columns.Count > 16_384)
            throw new InvalidDataException("Размер таблицы превышает предел XLSX. Выберите CSV или JSON.");

        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Результат");
        if (options.HasHeader && table.Columns.Count > 0)
        {
            for (var i = 0; i < table.Columns.Count; i++)
                sheet.Cell(1, i + 1).Value = table.Columns[i];
            sheet.Range(1, 1, 1, table.Columns.Count).Style.Font.Bold = true;
            sheet.SheetView.FreezeRows(1);
        }

        for (var row = 0; row < table.Rows.Count; row++)
        {
            ReportRow(progress, "Подготовка листа", row, table.Rows.Count, token);
            for (var column = 0; column < table.Rows[row].Length; column++)
            {
                var value = table.Rows[row][column];
                if (value is not null)
                    sheet.Cell(row + firstDataRow, column + 1).Value = value switch
                    {
                        bool flag => flag,
                        double number => number,
                        long number when number is > -1_000_000_000_000_000 and < 1_000_000_000_000_000 => (double)number,
                        decimal number when FitsExcelPrecision(number) => (double)number,
                        DateTime date => date,
                        TimeSpan time => time,
                        _ => TableData.Display(value)
                    };
            }
        }

        token.ThrowIfCancellationRequested();
        progress?.Report(new("Упаковка XLSX"));
        workbook.SaveAs(path);
    }

    private static bool FitsExcelPrecision(decimal number)
    {
        // Excel хранит до 15 значащих десятичных цифр.
        var formatted = ((double)number).ToString("G15", CultureInfo.InvariantCulture);
        return decimal.TryParse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture, out var roundTrip) &&
               roundTrip == number;
    }

    private static async Task WriteJsonAsync(string path, TableData table, TableFileOptions options, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        await using var json = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        json.WriteStartArray();
        for (var row = 0; row < table.Rows.Count; row++)
        {
            ReportRow(progress, "Запись JSON", row, table.Rows.Count, token);
            if (options.HasHeader)
                json.WriteStartObject();
            else
                json.WriteStartArray();
            for (var column = 0; column < table.Columns.Count; column++)
            {
                if (options.HasHeader)
                    json.WritePropertyName(table.Columns[column]);
                JsonSerializer.Serialize(json, table.Rows[row][column]);
            }
            if (options.HasHeader)
                json.WriteEndObject();
            else
                json.WriteEndArray();
            if (json.BytesPending > 65536)
                await json.FlushAsync(token).ConfigureAwait(false);
        }
        json.WriteEndArray();
        await json.FlushAsync(token).ConfigureAwait(false);
    }

    private static char ParseDelimiter(string delimiter)
    {
        if (!Delimiters.Contains(delimiter))
            throw new InvalidDataException("Допустимы точка с запятой, запятая, табуляция и вертикальная черта.");
        return delimiter[0];
    }

    private static Encoding GetEncoding(string name) => name switch
    {
        "UTF-8" => new UTF8Encoding(false, true),
        "UTF-8 BOM" => new UTF8Encoding(true, true),
        "UTF-16 LE" => new UnicodeEncoding(false, true, true),
        "Windows-1251" => Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
        _ => throw new InvalidDataException($"Кодировка «{name}» не поддерживается.")
    };

    internal static void ReportRow(IProgress<WorkProgress>? progress, string stage, int done, int? total,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (done % 256 == 0)
            progress?.Report(new(stage, done, total));
    }

    private sealed class TableBuilder
    {
        private readonly List<object?[]> _rows = [];
        private int _width;
        public List<string> Columns { get; } = [];
        public int Count => _rows.Count;

        public void AddHeaders(object?[] values, CancellationToken token)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < values.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Columns.Add(TableData.UniqueName(TableData.Display(values[i]), i, used));
            }
        }

        public void Add(object?[] values)
        {
            _width = Math.Max(_width, values.Length);
            _rows.Add(values);
        }

        public TableData Build(CancellationToken token)
        {
            var width = Math.Max(Columns.Count, _width);
            var used = new HashSet<string>(Columns, StringComparer.OrdinalIgnoreCase);
            while (Columns.Count < width)
                Columns.Add(TableData.UniqueName(null, Columns.Count, used));

            for (var i = 0; i < _rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = _rows[i];
                if (row.Length == width)
                    continue;
                Array.Resize(ref row, width);
                _rows[i] = row;
            }

            return new(Columns, _rows);
        }
    }
}
