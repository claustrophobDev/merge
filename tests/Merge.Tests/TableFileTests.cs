using System.Text;
using ClosedXML.Excel;
using Merge.Core;

namespace Merge.Tests;

public sealed class TableFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("merge-test-").FullName;
    private string FilePath(string name) => Path.Combine(_directory, name);

    [Theory]
    [InlineData("UTF-8")]
    [InlineData("UTF-8 BOM")]
    [InlineData("Windows-1251")]
    [InlineData("UTF-16 LE")]
    public async Task CsvRoundTripPreservesCyrillicQuotesAndIdentifiers(string encoding)
    {
        var path = FilePath("товары.csv");
        var table = new TableData(["Артикул", "Товар"], [["000117", "Набор; «Север»"], ["001", "Строка\nс переносом"]]);
        await TableFiles.WriteAsync(path, table, new(Delimiter: ";", Encoding: encoding), token: TestContextToken);
        var imported = await TableFiles.ReadAsync(path, new(Delimiter: TableFiles.AutoDelimiter, Encoding: encoding), TestContextToken);

        Assert.Equal(table.Columns, imported.Columns);
        Assert.Equal(table.Rows[0], imported.Rows[0]);
        Assert.Equal(table.Rows[1], imported.Rows[1]);
    }

    [Fact]
    public async Task CsvWithoutHeadersHandlesRaggedRowsAndDoesNotRunTypeInference()
    {
        var path = FilePath("rows.csv");
        await File.WriteAllTextAsync(path, "007,первый\n008\n009,третий,цена\n", TestContextToken);
        var imported = await TableFiles.ReadAsync(path, new(HasHeader: false, Delimiter: ","), TestContextToken);
        Assert.Equal(["Столбец 1", "Столбец 2", "Столбец 3"], imported.Columns);
        Assert.Equal(new object?[] { "008", null, null }, imported.Rows[1]);
    }

    [Fact]
    public async Task ImportRejectsInvalidData()
    {
        var csv = FilePath("broken.csv");
        await File.WriteAllTextAsync(csv, "Артикул;Описание\n001;abc\"def\n", TestContextToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => TableFiles.ReadAsync(csv, new(), TestContextToken));
        await File.WriteAllBytesAsync(csv, [0xff, 0xfe, 0x41], TestContextToken);
        await Assert.ThrowsAsync<DecoderFallbackException>(() => TableFiles.ReadAsync(csv, new(), TestContextToken));

        var json = FilePath("broken.json");
        await File.WriteAllTextAsync(json, """[{"код": "007"}, true]""", TestContextToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => TableFiles.ReadAsync(json, new(), TestContextToken));
    }

    [Fact]
    public async Task JsonRoundTripKeepsNullsNumbersNestedValuesAndLeadingZeros()
    {
        var path = FilePath("catalog.json");
        await File.WriteAllTextAsync(path, """[{"Артикул":"0002","Цена":14.5},{"Артикул":"0012","Склад":{"Юг":3}}]""",
            TestContextToken);
        var table = await TableFiles.ReadAsync(path, new(), TestContextToken);
        Assert.Equal(["Артикул", "Цена", "Склад"], table.Columns);
        Assert.Equal(new object?[] { "0002", 14.5m, null }, table.Rows[0]);
        Assert.Null(table.Rows[1][1]);

        var export = FilePath("export.json");
        await TableFiles.WriteAsync(export, table, new(), token: TestContextToken);
        var roundTrip = await TableFiles.ReadAsync(export, new(), TestContextToken);
        Assert.Equal("0012", roundTrip.Rows[1][0]);
        Assert.Equal("""{"Юг":3}""", TableData.Display(roundTrip.Rows[1][2]));
    }

    [Fact]
    public async Task ExcelSheetSelectionPreservesTextAndPaddedNumbers()
    {
        var path = FilePath("original.xlsx");
        using (var book = new XLWorkbook())
        {
            book.AddWorksheet("Первый");
            var sheet = book.AddWorksheet("Цены");
            sheet.Cell("B2").Value = "Артикул";
            sheet.Cell("C2").Value = "Цена";
            sheet.Cell("B3").Value = "00045";
            sheet.Cell("C3").Value = 42.5;
            sheet.Cell("B4").Value = 12;
            sheet.Cell("B4").Style.NumberFormat.Format = "00000";
            sheet.Cell("C4").Value = 68.5;
            book.SaveAs(path);
        }

        Assert.Equal(["Первый", "Цены"], TableFiles.ReadSheets(path, TestContextToken));
        var table = await TableFiles.ReadAsync(path, new(Sheet: "Цены"), TestContextToken);
        Assert.Equal(new object?[] { "00045", 42.5 }, table.Rows[0]);
        Assert.Equal(new object?[] { "00012", 68.5 }, table.Rows[1]);
        var export = FilePath("export.xlsx");
        await TableFiles.WriteAsync(export, table, new(), token: TestContextToken);
        using var exported = new XLWorkbook(export);
        Assert.Equal(XLDataType.Text, exported.Worksheet(1).Cell("A3").DataType);
        Assert.Equal("00012", exported.Worksheet(1).Cell("A3").GetString());
    }

    [Fact]
    public async Task CancelledExportAndUnapprovedOverwritePreserveExistingFile()
    {
        var path = FilePath("original.csv");
        await File.WriteAllTextAsync(path, "оригинал", TestContextToken);
        var table = new TableData(["Артикул"], [["0003"]]);
        await Assert.ThrowsAsync<IOException>(() => TableFiles.WriteAsync(path, table, new(), token: TestContextToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TableFiles.WriteAsync(path, table, new(), overwrite: true, token: new CancellationToken(true)));
        Assert.Equal("оригинал", await File.ReadAllTextAsync(path, TestContextToken));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task DemonstrationFilesProduceEightCheapestOffers()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "samples");
        var excel = await TableFiles.ReadAsync(Path.Combine(folder, "price-sever.xlsx"), new(Sheet: "Текущий прайс"), TestContextToken);
        var csv = await TableFiles.ReadAsync(Path.Combine(folder, "price-volna.csv"), new(Delimiter: TableFiles.AutoDelimiter), TestContextToken);
        var json = await TableFiles.ReadAsync(Path.Combine(folder, "price-mayak.json"), new(), TestContextToken);
        var append = new TableOperation(OperationKind.Append);
        var combined = TableOperations.Run(excel, append, csv, TestContextToken).Table;
        combined = TableOperations.Run(combined, append, json, TestContextToken).Table;
        var result = TableOperations.Run(combined, new(OperationKind.MinimumPrice, ["Артикул", "Цена"]), token: TestContextToken);

        Assert.Equal(8, result.Table.Rows.Count);
        Assert.Equal(4, result.Warnings);
        var winner = Assert.Single(result.Table.Rows, row => TableData.Display(row[0]) == "00017");
        Assert.Equal("Волна", winner[3]);
    }

    [Fact]
    public async Task ExcelExportWritesValuesBeyondExcelPrecisionAsText()
    {
        var path = FilePath("precision.xlsx");
        var table = new TableData(["Цена", "Точное значение"], [[1234.56m, 1234567890.12345678m]]);
        await TableFiles.WriteAsync(path, table, new(), token: TestContextToken);

        using var workbook = new XLWorkbook(path);
        var sheet = workbook.Worksheet(1);
        Assert.Equal(1234.56, sheet.Cell("A2").GetDouble());
        Assert.Equal(XLDataType.Text, sheet.Cell("B2").DataType);
        Assert.Equal("1234567890.12345678", sheet.Cell("B2").GetString());
    }

    private static CancellationToken TestContextToken => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
