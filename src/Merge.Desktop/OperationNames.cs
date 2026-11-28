using Merge.Core;

namespace Merge.Desktop;

internal static class OperationNames
{
    public static string Name(OperationKind kind) => kind switch
    {
        OperationKind.Join => "Объединить по ключам",
        OperationKind.Append => "Добавить строки таблицы",
        OperationKind.Deduplicate => "Удалить дубликаты",
        OperationKind.Filter => "Отфильтровать строки",
        OperationKind.Sort => "Отсортировать строки",
        OperationKind.Rename => "Переименовать столбец",
        OperationKind.Delete => "Удалить столбец",
        OperationKind.Move => "Переместить столбец",
        OperationKind.Trim => "Обрезать пробелы",
        OperationKind.RemoveBlankRows => "Удалить пустые строки",
        OperationKind.Replace => "Заменить текст",
        OperationKind.Convert => "Изменить тип",
        OperationKind.MinimumPrice => "Найти минимальную цену",
        _ => kind.ToString()
    };
}
