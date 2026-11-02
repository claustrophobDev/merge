using System.Globalization;

namespace Merge.Core;

public enum OperationKind
{
    Join, Append, Deduplicate, Filter, Sort, Rename, Delete, Move, Trim, RemoveBlankRows, Replace, Convert, MinimumPrice
}

public enum JoinKind { Left, Inner, Full }
public enum FilterKind { Contains, Equals, IsBlank, IsNotBlank, Greater, Less }
public enum ColumnType { Text, Integer, Decimal, Date, Boolean }

public sealed record TableOperation(OperationKind Kind, string[]? Columns = null, string[]? OtherColumns = null,
    string? Source = null, string? Value = null, string? Replacement = null, JoinKind Join = JoinKind.Left,
    FilterKind Filter = FilterKind.Contains, ColumnType Type = ColumnType.Text, bool Descending = false,
    int Position = 1, string Culture = "ru-RU", bool KeepInvalid = true);

public sealed record OperationResult(TableData Table, int Warnings = 0);

public static class TableOperations
{
    public static OperationResult Run(TableData table, TableOperation operation, TableData? other = null,
        CancellationToken token = default, IProgress<WorkProgress>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var columns = operation.Columns?.Select(table.ColumnIndex).ToArray() ?? [];
        var column = columns.Length == 0 ? -1 : columns[0];
        var result = operation.Kind switch
        {
            OperationKind.Join => new(Join(table, RequireOther(other), columns, operation, token, progress)),
            OperationKind.Append => new(Append(table, RequireOther(other), token, progress)),
            OperationKind.Deduplicate => new(Deduplicate(table, columns, token, progress)),
            OperationKind.Filter => new(Filter(table, columns, operation, token, progress)),
            OperationKind.Sort => new(Sort(table, RequireColumn(column), operation, token, progress)),
            OperationKind.Rename => new(Rename(table, RequireColumn(column), operation.Value)),
            OperationKind.Delete => new(Delete(table, RequireColumn(column), token, progress)),
            OperationKind.Move => new(Move(table, RequireColumn(column), operation.Position, token, progress)),
            OperationKind.Trim => new(Transform(table, columns, value => value is string text ? text.Trim() : value, token, progress)),
            OperationKind.RemoveBlankRows => new(SelectRows(table, row => !row.All(TableData.IsBlank), token, progress)),
            OperationKind.Replace => new(Replace(table, columns, operation, token, progress)),
            OperationKind.Convert => ConvertColumn(table, RequireColumn(column), operation, token, progress),
            OperationKind.MinimumPrice => MinimumPrice(table, columns, operation, token, progress),
            _ => throw new InvalidDataException("Неизвестная операция.")
        };
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static TableData RequireOther(TableData? table) =>
        table ?? throw new InvalidDataException("Выберите вторую таблицу.");

    private static int RequireColumn(int column) =>
        column >= 0 ? column : throw new InvalidDataException("Выберите столбец.");

    private static TableData Join(TableData left, TableData right, int[] leftKeys, TableOperation operation,
        CancellationToken token, IProgress<WorkProgress>? progress)
    {
        var rightKeys = operation.OtherColumns?.Select(right.ColumnIndex).ToArray() ?? [];
        if (leftKeys.Length == 0 || leftKeys.Length != rightKeys.Length)
            throw new InvalidDataException("Выберите одинаковое количество ключей в обеих таблицах.");
        if (leftKeys.Distinct().Count() != leftKeys.Length || rightKeys.Distinct().Count() != rightKeys.Length)
            throw new InvalidDataException("Столбец ключа должен встречаться один раз.");

        var addedColumns = Enumerable.Range(0, right.Columns.Count).Except(rightKeys).ToArray();
        var used = new HashSet<string>(left.Columns, StringComparer.OrdinalIgnoreCase);
        var names = left.Columns.Concat(addedColumns.Select(index => TableData.UniqueName(right.Columns[index], index, used))).ToArray();
        var rowsByKey = new Dictionary<string[], List<int>>(RowKeyComparer.Instance);
        for (var i = 0; i < right.Rows.Count; i++)
        {
            WorkProgress.ReportRow(progress, "Индексирование второй таблицы", i, right.Rows.Count, token);
            var key = Key(right.Rows[i], rightKeys);
            if (key.Any(string.IsNullOrWhiteSpace))
                continue;
            if (!rowsByKey.TryGetValue(key, out var matchingRows))
                rowsByKey.Add(key, matchingRows = []);
            matchingRows.Add(i);
        }

        var rows = new List<object?[]>();
        var matchedRightRows = operation.Join == JoinKind.Full ? new bool[right.Rows.Count] : null;
        for (var i = 0; i < left.Rows.Count; i++)
        {
            WorkProgress.ReportRow(progress, "Объединение таблиц", i, left.Rows.Count, token);
            var leftRow = left.Rows[i];
            if (rowsByKey.TryGetValue(Key(leftRow, leftKeys), out var matchingRows))
            {
                foreach (var index in matchingRows)
                {
                    token.ThrowIfCancellationRequested();
                    rows.Add(MergeRow(leftRow, right.Rows[index]));
                    if (matchedRightRows is not null)
                        matchedRightRows[index] = true;
                }
            }
            else if (operation.Join != JoinKind.Inner)
                rows.Add(MergeRow(leftRow, null));
        }

        if (matchedRightRows is not null)
        {
            for (var i = 0; i < right.Rows.Count; i++)
            {
                WorkProgress.ReportRow(progress, "Добавление строк второй таблицы", i, right.Rows.Count, token);
                if (!matchedRightRows[i])
                    rows.Add(MergeRow(null, right.Rows[i]));
            }
        }

        return new(names, rows);

        object?[] MergeRow(object?[]? leftRow, object?[]? rightRow)
        {
            var row = new object?[names.Length];
            if (leftRow is not null)
                leftRow.CopyTo(row, 0);
            if (rightRow is null)
                return row;

            if (leftRow is null)
            {
                for (var i = 0; i < leftKeys.Length; i++)
                    row[leftKeys[i]] = rightRow[rightKeys[i]];
            }
            for (var i = 0; i < addedColumns.Length; i++)
                row[left.Columns.Count + i] = rightRow[addedColumns[i]];
            return row;
        }
    }

    private static TableData Append(TableData left, TableData right, CancellationToken token, IProgress<WorkProgress>? progress)
    {
        var names = left.Columns.ToList();
        var positions = names.Select((name, index) => (name, index))
            .ToDictionary(item => item.name, item => item.index, StringComparer.OrdinalIgnoreCase);
        var rightPositions = new int[right.Columns.Count];
        for (var i = 0; i < right.Columns.Count; i++)
        {
            var name = right.Columns[i];
            if (!positions.TryGetValue(name, out var position))
            {
                position = names.Count;
                positions.Add(name, position);
                names.Add(name);
            }
            rightPositions[i] = position;
        }

        var total = checked(left.Rows.Count + right.Rows.Count);
        var rows = new List<object?[]>(total);
        foreach (var row in left.Rows)
        {
            WorkProgress.ReportRow(progress, "Добавление строк", rows.Count, total, token);
            if (row.Length == names.Count)
                rows.Add(row);
            else
            {
                var expanded = new object?[names.Count];
                row.CopyTo(expanded, 0);
                rows.Add(expanded);
            }
        }
        foreach (var row in right.Rows)
        {
            WorkProgress.ReportRow(progress, "Добавление строк", rows.Count, total, token);
            var expanded = new object?[names.Count];
            for (var i = 0; i < rightPositions.Length; i++)
                expanded[rightPositions[i]] = row[i];
            rows.Add(expanded);
        }
        return new(names, rows);
    }

    private static TableData Deduplicate(TableData table, int[] columns, CancellationToken token, IProgress<WorkProgress>? progress)
    {
        columns = SelectedOrAllColumns(table, columns);
        var seen = new HashSet<string[]>(RowKeyComparer.Instance);
        return SelectRows(table, row => seen.Add(Key(row, columns)), token, progress);
    }

    private static TableData Filter(TableData table, int[] columns, TableOperation operation, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        columns = SelectedOrAllColumns(table, columns);
        var value = operation.Value ?? "";
        var culture = CultureInfo.GetCultureInfo(operation.Culture);
        var threshold = 0m;
        if (operation.Filter is FilterKind.Greater or FilterKind.Less && !TryNumber(value, culture, out threshold))
            throw new InvalidDataException("Введите число для сравнения.");

        return SelectRows(table, row => operation.Filter switch
        {
            FilterKind.IsBlank => columns.All(index => TableData.IsBlank(row[index])),
            FilterKind.IsNotBlank => columns.Any(index => !TableData.IsBlank(row[index])),
            FilterKind.Contains => columns.Any(index => TableData.Display(row[index]).Contains(value, StringComparison.OrdinalIgnoreCase)),
            FilterKind.Equals => columns.Any(index => string.Equals(TableData.Display(row[index]), value, StringComparison.OrdinalIgnoreCase)),
            _ => columns.Any(index => TryNumber(row[index], culture, out var number) &&
                (operation.Filter == FilterKind.Greater ? number > threshold : number < threshold))
        }, token, progress);
    }

    private static TableData Sort(TableData table, int column, TableOperation operation, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        var indexes = new int[table.Rows.Count];
        for (var i = 0; i < indexes.Length; i++)
        {
            WorkProgress.ReportRow(progress, "Подготовка сортировки", i, indexes.Length, token);
            indexes[i] = i;
        }

        progress?.Report(new("Сортировка"));
        var culture = CultureInfo.GetCultureInfo(operation.Culture);
        try
        {
            Array.Sort(indexes, (left, right) =>
            {
                token.ThrowIfCancellationRequested();
                var first = table.Rows[left][column];
                var second = table.Rows[right][column];
                var firstIsBlank = TableData.IsBlank(first);
                if (firstIsBlank != TableData.IsBlank(second))
                    return firstIsBlank ? 1 : -1;

                var order = CompareCells(first, second, culture);
                if (order == 0)
                    return left.CompareTo(right);
                return operation.Descending ? -Math.Sign(order) : order;
            });
        }
        catch (InvalidOperationException error) when (error.InnerException is OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw;
        }

        var rows = new object?[indexes.Length][];
        for (var i = 0; i < indexes.Length; i++)
        {
            WorkProgress.ReportRow(progress, "Подготовка результата", i, indexes.Length, token);
            rows[i] = table.Rows[indexes[i]];
        }
        return new(table.Columns, rows);
    }

    private static int CompareCells(object? left, object? right, CultureInfo culture) => (left, right) switch
    {
        (DateTime first, DateTime second) => first.CompareTo(second),
        (bool first, bool second) => first.CompareTo(second),
        (double first, double second) => first.CompareTo(second),
        _ when IsNumber(left) && IsNumber(right) =>
            TryNumber(left, culture, out var first) && TryNumber(right, culture, out var second)
                ? first.CompareTo(second)
                : Convert.ToDouble(left).CompareTo(Convert.ToDouble(right)),
        _ => CompareTextAndTypes(left, right)
    };

    private static int CompareTextAndTypes(object? left, object? right)
    {
        var typeOrder = SortGroup(left).CompareTo(SortGroup(right));
        return typeOrder == 0 ? StringComparer.OrdinalIgnoreCase.Compare(TableData.Display(left), TableData.Display(right)) : typeOrder;
    }

    private static int SortGroup(object? value) => value switch
    {
        double or decimal or long => 0,
        DateTime => 1,
        bool => 2,
        _ => 3
    };

    private static bool IsNumber(object? value) => value is double or decimal or long;

    private static TableData Rename(TableData table, int column, string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) ||
            table.Columns.Where((_, index) => index != column).Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Укажите непустое уникальное имя столбца.");
        var names = table.Columns.ToArray();
        names[column] = name;
        return new(names, table.Rows);
    }

    private static TableData Delete(TableData table, int column, CancellationToken token, IProgress<WorkProgress>? progress)
    {
        if (table.Columns.Count == 1)
            throw new InvalidDataException("В таблице должен остаться хотя бы один столбец.");
        return Project(table, Enumerable.Range(0, table.Columns.Count).Where(index => index != column).ToArray(), token, progress);
    }

    private static TableData Move(TableData table, int column, int position, CancellationToken token, IProgress<WorkProgress>? progress)
    {
        if (position < 1 || position > table.Columns.Count)
            throw new InvalidDataException($"Позиция должна быть от 1 до {table.Columns.Count}.");
        var order = Enumerable.Range(0, table.Columns.Count).ToList();
        order.RemoveAt(column);
        order.Insert(position - 1, column);
        return Project(table, order, token, progress);
    }

    private static TableData Project(TableData table, IReadOnlyList<int> columns, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        var rows = new object?[table.Rows.Count][];
        for (var i = 0; i < rows.Length; i++)
        {
            WorkProgress.ReportRow(progress, "Изменение столбцов", i, rows.Length, token);
            var source = table.Rows[i];
            var row = new object?[columns.Count];
            for (var j = 0; j < columns.Count; j++)
                row[j] = source[columns[j]];
            rows[i] = row;
        }
        return new(columns.Select(index => table.Columns[index]).ToArray(), rows);
    }

    private static TableData Replace(TableData table, int[] columns, TableOperation operation,
        CancellationToken token, IProgress<WorkProgress>? progress)
    {
        if (string.IsNullOrEmpty(operation.Value))
            throw new InvalidDataException("Введите текст для поиска.");
        return Transform(table, columns, value => value is string text
            ? text.Replace(operation.Value, operation.Replacement ?? "", StringComparison.Ordinal)
            : value, token, progress);
    }

    private static OperationResult ConvertColumn(TableData table, int column, TableOperation operation,
        CancellationToken token, IProgress<WorkProgress>? progress)
    {
        var invalid = 0;
        var culture = CultureInfo.GetCultureInfo(operation.Culture);
        var result = Transform(table, [column], value =>
        {
            if (TableData.IsBlank(value))
                return null;
            var text = TableData.Display(value).Trim();
            switch (operation.Type)
            {
                case ColumnType.Text:
                    return TableData.Display(value);
                case ColumnType.Integer when TryNumber(value, culture, out var whole) &&
                    whole == decimal.Truncate(whole) && whole >= long.MinValue && whole <= long.MaxValue:
                    return (long)whole;
                case ColumnType.Decimal when TryNumber(value, culture, out var number):
                    return number;
                case ColumnType.Date when value is DateTime:
                    return value;
                case ColumnType.Date when DateTime.TryParse(text, culture, DateTimeStyles.None, out var date):
                    return date;
                case ColumnType.Boolean when bool.TryParse(text, out var flag):
                    return flag;
                case ColumnType.Boolean when text is "1" or "0":
                    return text == "1";
            }
            invalid++;
            return operation.KeepInvalid ? value : null;
        }, token, progress);
        return new(result, invalid);
    }

    private static OperationResult MinimumPrice(TableData table, int[] columns, TableOperation operation,
        CancellationToken token, IProgress<WorkProgress>? progress)
    {
        if (columns.Length != 2 || columns[0] == columns[1])
            throw new InvalidDataException("Выберите разные столбцы артикула и цены.");

        var skuColumn = columns[0];
        var priceColumn = columns[1];
        var warnings = 0;
        var cheapestBySku = new Dictionary<string, (int Index, decimal Price)>(StringComparer.Ordinal);
        var culture = CultureInfo.GetCultureInfo(operation.Culture);
        for (var i = 0; i < table.Rows.Count; i++)
        {
            WorkProgress.ReportRow(progress, "Сравнение цен", i, table.Rows.Count, token);
            var row = table.Rows[i];
            var sku = TableData.Display(row[skuColumn]);
            if (string.IsNullOrWhiteSpace(sku) || !TryNumber(row[priceColumn], culture, out var price))
            {
                warnings++;
                continue;
            }
            if (!cheapestBySku.TryGetValue(sku, out var current) || price < current.Price)
                cheapestBySku[sku] = (i, price);
        }

        var rows = new List<object?[]>(cheapestBySku.Count);
        for (var i = 0; i < table.Rows.Count; i++)
        {
            WorkProgress.ReportRow(progress, "Подготовка списка поставщиков", i, table.Rows.Count, token);
            var row = table.Rows[i];
            if (cheapestBySku.TryGetValue(TableData.Display(row[skuColumn]), out var best) && best.Index == i)
                rows.Add(row);
        }
        return new(new(table.Columns, rows), warnings);
    }

    private static bool TryNumber(object? value, CultureInfo culture, out decimal number)
    {
        const NumberStyles styles = NumberStyles.Float;
        if (value is decimal exact)
        {
            number = exact;
            return true;
        }
        if (value is long whole)
        {
            number = whole;
            return true;
        }
        if (IsNumber(value))
            return decimal.TryParse(TableData.Display(value), styles, CultureInfo.InvariantCulture, out number);
        var text = TableData.Display(value);
        return decimal.TryParse(text, styles, culture, out number) ||
               decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out number);
    }

    private static TableData Transform(TableData table, int[] columns, Func<object?, object?> transform, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        columns = SelectedOrAllColumns(table, columns);
        var rows = new object?[table.Rows.Count][];
        for (var i = 0; i < rows.Length; i++)
        {
            WorkProgress.ReportRow(progress, "Изменение значений", i, rows.Length, token);
            var original = table.Rows[i];
            var row = original;
            foreach (var column in columns)
            {
                var value = transform(original[column]);
                if (Equals(value, original[column]))
                    continue;
                if (ReferenceEquals(row, original))
                    row = (object?[])original.Clone();
                row[column] = value;
            }
            rows[i] = row;
        }
        return new(table.Columns, rows);
    }

    private static int[] SelectedOrAllColumns(TableData table, int[] columns) =>
        columns.Length > 0 ? columns : Enumerable.Range(0, table.Columns.Count).ToArray();

    private static TableData SelectRows(TableData table, Func<object?[], bool> predicate, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        var rows = new List<object?[]>();
        for (var i = 0; i < table.Rows.Count; i++)
        {
            WorkProgress.ReportRow(progress, "Отбор строк", i, table.Rows.Count, token);
            if (predicate(table.Rows[i]))
                rows.Add(table.Rows[i]);
        }
        return new(table.Columns, rows);
    }

    private static string[] Key(object?[] row, int[] columns)
    {
        var key = new string[columns.Length];
        for (var i = 0; i < key.Length; i++)
            key[i] = TableData.Display(row[columns[i]]);
        return key;
    }

    private sealed class RowKeyComparer : IEqualityComparer<string[]>
    {
        public static RowKeyComparer Instance { get; } = new();

        public bool Equals(string[]? left, string[]? right) => ReferenceEquals(left, right) ||
            left is not null && right is not null && left.AsSpan().SequenceEqual(right);

        public int GetHashCode(string[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
                hash.Add(value, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }
}
