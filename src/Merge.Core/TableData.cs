using System.Globalization;

namespace Merge.Core;

public sealed record TableData(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows)
{
    public int ColumnIndex(string name)
    {
        for (var i = 0; i < Columns.Count; i++)
        {
            if (Columns[i] == name)
                return i;
        }

        throw new InvalidDataException($"Столбец «{name}» отсутствует.");
    }

    public static string UniqueName(string? name, int index, HashSet<string> used)
    {
        var original = string.IsNullOrWhiteSpace(name) ? $"Столбец {index + 1}" : name.Trim();
        var candidate = original;
        for (var suffix = 2; !used.Add(candidate); suffix++)
            candidate = $"{original} ({suffix})";

        return candidate;
    }

    public static bool IsBlank(object? value) => value is null || value is string text && string.IsNullOrWhiteSpace(text);

    public static string Display(object? value) => value switch
    {
        null => "",
        DateTime date => date.TimeOfDay == TimeSpan.Zero
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : date.ToString("O", CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        decimal number => number.ToString("G29", CultureInfo.InvariantCulture),
        IFormattable item => item.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}

public readonly record struct WorkProgress(string Stage, int Done = 0, int? Total = null)
{
    internal static void ReportRow(IProgress<WorkProgress>? progress, string stage, int row, int? total,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (row % 256 == 0)
            progress?.Report(new(stage, row, total));
    }
}
