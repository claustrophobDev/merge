using Merge.Core;

namespace Merge.Tests;

public sealed class TableOperationTests
{
    [Fact]
    public void FullJoinUsesCompositeKeysAndKeepsUnmatchedAndDuplicateRows()
    {
        var left = new TableData(["Артикул", "Склад", "Цена"],
            [["001", "А", 20m], ["001", "Б", 30m], [null, "Б", 15m]]);
        var right = new TableData(["Код", "Место", "Цена"],
            [["001", "А", 17m], ["001", "А", 18m], ["1", "А", 19m], [null, "Б", 99m]]);

        var merged = TableOperations.Run(left, new(OperationKind.Join,
            ["Артикул", "Склад"], ["Код", "Место"], Join: JoinKind.Full), right, TestToken).Table;

        Assert.Equal(["Артикул", "Склад", "Цена", "Цена (2)"], merged.Columns);
        Assert.Equal(6, merged.Rows.Count);
        Assert.Equal(new object?[] { "001", "А", 20m, 17m }, merged.Rows[0]);
        Assert.Equal(new object?[] { "001", "А", 20m, 18m }, merged.Rows[1]);
        Assert.Null(merged.Rows[2][3]);
        Assert.Null(merged.Rows[3][3]);
        Assert.Equal(new object?[] { "1", "А", null, 19m }, merged.Rows[4]);
        Assert.Equal(new object?[] { null, "Б", null, 99m }, merged.Rows[5]);
    }

    [Theory]
    [InlineData(JoinKind.Left, 2)]
    [InlineData(JoinKind.Inner, 1)]
    public void JoinModesHandleUnmatchedRows(JoinKind kind, int count)
    {
        var left = new TableData(["Код"], [["007"], ["008"]]);
        var right = new TableData(["Артикул", "Остаток"], [["007", 2m]]);
        var result = TableOperations.Run(left, new(OperationKind.Join, ["Код"], ["Артикул"], Join: kind), right, TestToken);
        Assert.Equal(count, result.Table.Rows.Count);
        Assert.Equal(new object?[] { "007", 2m }, result.Table.Rows[0]);
    }

    [Fact]
    public void DeduplicationKeepsFirstRowWithoutCollapsingDifferentIdentifiers()
    {
        var source = new TableData(["Артикул", "Описание"], [["001", "первый"], ["001", "второй"],
            ["1", "третий"], [null, "пустой"], ["", "ещё один"]]);
        var result = TableOperations.Run(source, new(OperationKind.Deduplicate, ["Артикул"]), token: TestToken).Table;

        Assert.Equal(new object?[] { "001", "1", null }, result.Rows.Select(row => row[0]));
        Assert.Equal("первый", result.Rows[0][1]);
        Assert.Equal(5, source.Rows.Count);
    }

    [Fact]
    public void TrimmingAndRemovingEmptyRowsPreserveZeroAndFalse()
    {
        var source = new TableData(["Артикул", "Значение"], [[null, "  "], [" 001 ", null], [null, 0m], ["", false]]);
        var trimmed = TableOperations.Run(source, new(OperationKind.Trim), token: TestToken).Table;
        var result = TableOperations.Run(trimmed, new(OperationKind.RemoveBlankRows), token: TestToken).Table;

        Assert.Equal(3, result.Rows.Count);
        Assert.Equal("001", result.Rows[0][0]);
        Assert.Equal(0m, result.Rows[1][1]);
        Assert.Equal(false, result.Rows[2][1]);
        Assert.Equal(" 001 ", source.Rows[1][0]);
    }

    [Fact]
    public void ConversionReportsInvalidValuesAndCanKeepOrClearThem()
    {
        var source = new TableData(["Цена"], [["1,25"], ["2.50"], ["нет"], [" "], [null], ["0"]]);
        var operation = new TableOperation(OperationKind.Convert, ["Цена"], Type: ColumnType.Decimal);
        var kept = TableOperations.Run(source, operation, token: TestToken);
        var cleared = TableOperations.Run(source, operation with { KeepInvalid = false }, token: TestToken);

        Assert.Equal(1, kept.Warnings);
        Assert.Equal(1, cleared.Warnings);
        Assert.Equal(new object?[] { 1.25m, 2.50m, "нет", null, null, 0m }, kept.Table.Rows.Select(row => row[0]));
        Assert.Null(cleared.Table.Rows[2][0]);
        Assert.Throws<InvalidDataException>(() => TableOperations.Run(source, new(OperationKind.Sort, ["Артикул"]), token: TestToken));
        Assert.Throws<InvalidDataException>(() => TableOperations.Run(source, new(OperationKind.Filter, ["Цена"],
            Value: "нет", Filter: FilterKind.Greater), token: TestToken));
    }

    [Fact]
    public void MinimumPriceAfterAppendAlignsColumnsAndKeepsFirstOfferOnTie()
    {
        var left = new TableData(["Артикул", "Цена", "Поставщик"],
            [["001", "120,5", "А"], ["002", "0", "А"], ["003", "по запросу", "А"]]);
        var right = new TableData(["Поставщик", "Артикул", "Цена", "Склад"],
            [["Б", "001", 99m, "Юг"], ["Б", "002", 0m, "Юг"], ["Б", null, 1m, "Юг"]]);
        var combined = TableOperations.Run(left, new(OperationKind.Append), right, TestToken).Table;
        var result = TableOperations.Run(combined, new(OperationKind.MinimumPrice, ["Артикул", "Цена"]), token: TestToken);

        Assert.Equal(["Артикул", "Цена", "Поставщик", "Склад"], result.Table.Columns);
        Assert.Equal(2, result.Warnings);
        Assert.Equal(new object?[] { "002", "0", "А", null }, result.Table.Rows[0]);
        Assert.Equal(new object?[] { "001", 99m, "Б", "Юг" }, result.Table.Rows[1]);
    }

    [Fact]
    public void ColumnChangesAndSortingKeepDataAligned()
    {
        var source = new TableData(["Код", "Цена", "Примечание"],
            [["02", 2m, ""], ["01", 10m, ""], ["03", null, ""], ["04", 2m, ""]]);
        var sorted = TableOperations.Run(source, new(OperationKind.Sort, ["Цена"], Descending: true), token: TestToken).Table;
        var renamed = TableOperations.Run(sorted, new(OperationKind.Rename, ["Код"], Value: "Артикул"), token: TestToken).Table;
        var moved = TableOperations.Run(renamed, new(OperationKind.Move, ["Цена"], Position: 1), token: TestToken).Table;
        var result = TableOperations.Run(moved, new(OperationKind.Delete, ["Примечание"]), token: TestToken).Table;

        Assert.Equal(["Цена", "Артикул"], result.Columns);
        Assert.Equal(new object?[] { "01", "02", "04", "03" }, result.Rows.Select(row => row[1]));
    }

    [Fact]
    public void OperationsRespectCancellation()
    {
        var table = new TableData(["Код"], [["01"]]);
        Assert.Throws<OperationCanceledException>(() => TableOperations.Run(table,
            new(OperationKind.Deduplicate), token: new CancellationToken(true)));
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
}
