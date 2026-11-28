using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Merge.Core;

namespace Merge.Desktop;

public sealed partial class MainWindow
{
    private Func<TableOperation>? _readOperation;
    private ComboBox? _sourcePicker;

    private void OperationSelected(object? sender, SelectionChangedEventArgs e)
    {
        _viewModel.DismissPreview();
        BuildOperationEditor();
    }

    private async void PreviewClicked(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanEdit || _readOperation is null)
            return;
        var operation = _readOperation();
        var source = _sourcePicker?.SelectedItem as TableDocument;
        var inputs = source is null ? null : new Dictionary<string, TableDocument> { [source.Title] = source };
        if (await _viewModel.PreviewAsync(OperationNames.Name(operation.Kind), [operation], inputs))
            SearchBox.Text = "";
    }

    private void BuildOperationEditor()
    {
        OperationFields.Children.Clear();
        _readOperation = null;
        _sourcePicker = null;
        if (OperationPicker.SelectedItem is not Choice<OperationKind> action || _viewModel.Active is not { } document)
            return;
        var kind = action.Value;
        var columns = document.Table.Columns;
        var fields = OperationFields;
        ComboBox? column = null;
        ComboBox? secondColumn = null;
        ListBox? manyColumns = null;
        TextBox? value = null;
        TextBox? replacement = null;
        ComboBox? join = null;
        ComboBox? filter = null;
        ComboBox? type = null;
        ComboBox? sort = null;
        ComboBox? culture = null;
        NumericUpDown? position = null;
        CheckBox? keep = null;
        var keyPairs = new List<(ComboBox Left, ComboBox Right)>();

        switch (kind)
        {
            case OperationKind.Join:
            case OperationKind.Append:
                _sourcePicker = Track(Picker(OtherDocuments()));
                AddField(fields, "Вторая таблица", _sourcePicker);
                if (_sourcePicker.ItemCount == 0)
                    fields.Children.Add(Hint("Откройте ещё одну таблицу, чтобы использовать эту операцию."));
                else if (kind == OperationKind.Join)
                {
                    join = Track(Picker(new Choice<JoinKind>[]
                    {
                        new(JoinKind.Left, "Левое"), new(JoinKind.Inner, "Внутреннее"), new(JoinKind.Full, "Полное")
                    }));
                    AddField(fields, "Вид объединения", join);
                    AddJoinKeys(fields, columns, _sourcePicker, keyPairs);
                    fields.Children.Add(Hint("Пустые ключи пропускаются при поиске совпадений. Повторяющиеся ключи дают все пары."));
                }
                else
                    fields.Children.Add(Hint("Строки второй таблицы добавятся снизу. Столбцы сопоставляются по именам."));
                break;

            case OperationKind.Deduplicate:
            case OperationKind.Trim:
            case OperationKind.Replace:
                manyColumns = new ListBox { ItemsSource = columns, SelectionMode = SelectionMode.Multiple, MaxHeight = 166 };
                manyColumns.SelectionChanged += (_, _) => _viewModel.DismissPreview();
                AddField(fields, "Столбцы", manyColumns);
                fields.Children.Add(Hint("Если ничего не выбрано, используются все столбцы."));
                if (kind == OperationKind.Deduplicate)
                    fields.Children.Add(Hint("В каждой группе одинаковых строк сохраняется первая."));
                if (kind == OperationKind.Replace)
                {
                    value = Track(new TextBox());
                    replacement = Track(new TextBox());
                    AddField(fields, "Искать", value);
                    AddField(fields, "Заменить на", replacement);
                    fields.Children.Add(Hint("Поиск учитывает регистр. Пустая замена удаляет найденный текст."));
                }
                break;

            case OperationKind.Filter:
                Choice<string?>[] filterColumns = [new(null, "Все столбцы"), .. columns.Select(name => new Choice<string?>(name, name))];
                column = Track(Picker(filterColumns));
                AddField(fields, "Столбец", column);
                filter = Track(Picker(new Choice<FilterKind>[]
                {
                    new(FilterKind.Contains, "Содержит"), new(FilterKind.Equals, "Равно"),
                    new(FilterKind.IsBlank, "Пусто"), new(FilterKind.IsNotBlank, "Заполнено"),
                    new(FilterKind.Greater, "Больше числа"), new(FilterKind.Less, "Меньше числа")
                }));
                AddField(fields, "Условие", filter);
                value = Track(new TextBox());
                var filterValue = NewFields();
                AddField(filterValue, "Значение", value);
                fields.Children.Add(filterValue);
                culture = CulturePicker();
                var filterCulture = NewFields();
                AddField(filterCulture, "Формат чисел", culture);
                filterCulture.IsVisible = false;
                fields.Children.Add(filterCulture);
                filter.SelectionChanged += (_, _) =>
                {
                    var selected = (filter.SelectedItem as Choice<FilterKind>)?.Value;
                    filterValue.IsVisible = selected is not (FilterKind.IsBlank or FilterKind.IsNotBlank);
                    filterCulture.IsVisible = selected is FilterKind.Greater or FilterKind.Less;
                };
                break;

            case OperationKind.RemoveBlankRows:
                fields.Children.Add(Hint("Удаляются строки, в которых все ячейки пустые или состоят из пробелов."));
                break;

            default:
                column = Track(Picker(columns));
                AddField(fields, kind == OperationKind.MinimumPrice ? "Артикул или идентификатор" : "Столбец", column);
                switch (kind)
                {
                    case OperationKind.Sort:
                        sort = Track(Picker(new[] { "По возрастанию", "По убыванию" }));
                        AddField(fields, "Порядок", sort);
                        fields.Children.Add(Hint("Текст сортируется как текст. Для числовой сортировки CSV измените тип столбца."));
                        break;
                    case OperationKind.Rename:
                        value = Track(new TextBox());
                        AddField(fields, "Новое название", value);
                        break;
                    case OperationKind.Move:
                        position = new NumericUpDown { Minimum = 1, Maximum = Math.Max(1, columns.Count), Value = 1, FormatString = "0" };
                        position.ValueChanged += (_, _) => _viewModel.DismissPreview();
                        AddField(fields, "Новая позиция", position);
                        break;
                    case OperationKind.Convert:
                        type = Track(Picker(new Choice<ColumnType>[]
                        {
                            new(ColumnType.Text, "Текст"), new(ColumnType.Integer, "Целое число"), new(ColumnType.Decimal, "Дробное число"),
                            new(ColumnType.Date, "Дата"), new(ColumnType.Boolean, "Логическое значение")
                        }));
                        AddField(fields, "Новый тип", type);
                        culture = CulturePicker();
                        AddField(fields, "Формат чисел и дат", culture);
                        keep = new CheckBox { Content = "Оставить значения с ошибками", IsChecked = true };
                        keep.IsCheckedChanged += (_, _) => _viewModel.DismissPreview();
                        fields.Children.Add(keep);
                        fields.Children.Add(Hint("Для артикулов и кодов с ведущими нулями используйте тип «Текст»."));
                        break;
                    case OperationKind.MinimumPrice:
                        secondColumn = Track(Picker(columns, columns.Count > 1 ? 1 : 0));
                        AddField(fields, "Столбец цены", secondColumn);
                        culture = CulturePicker();
                        AddField(fields, "Формат чисел", culture);
                        fields.Children.Add(Hint("Сохраняется самое дешёвое предложение для каждого артикула. При равных ценах сохраняется первое."));
                        break;
                }
                break;
        }

        _readOperation = () =>
        {
            var selected = column?.SelectedItem is Choice<string?> choice ? choice.Value : column?.SelectedItem as string;
            var selectedColumns = kind switch
            {
                OperationKind.Join => keyPairs.Select(pair => pair.Left.SelectedItem).OfType<string>().ToArray(),
                OperationKind.Deduplicate or OperationKind.Trim or OperationKind.Replace =>
                    manyColumns!.SelectedItems!.OfType<string>().ToArray(),
                OperationKind.MinimumPrice => new[] { selected, secondColumn?.SelectedItem as string }.OfType<string>().ToArray(),
                _ => selected is null ? [] : [selected]
            };
            return new(kind, selectedColumns, keyPairs.Select(pair => pair.Right.SelectedItem).OfType<string>().ToArray(),
                (_sourcePicker?.SelectedItem as TableDocument)?.Title, value?.Text, replacement?.Text,
                (join?.SelectedItem as Choice<JoinKind>)?.Value ?? JoinKind.Left,
                (filter?.SelectedItem as Choice<FilterKind>)?.Value ?? FilterKind.Contains,
                (type?.SelectedItem as Choice<ColumnType>)?.Value ?? ColumnType.Text, sort?.SelectedIndex == 1,
                (int)(position?.Value ?? 1), (culture?.SelectedItem as Choice<string>)?.Value ?? "ru-RU",
                keep?.IsChecked ?? true);
        };
    }

    private void AddJoinKeys(Panel fields, IReadOnlyList<string> leftColumns, ComboBox source,
        List<(ComboBox Left, ComboBox Right)> keys)
    {
        var pairs = NewFields();
        fields.Children.Add(Hint("Для составного ключа добавьте несколько пар столбцов."));
        fields.Children.Add(pairs);

        var add = new Button { Content = "Добавить пару столбцов" };
        fields.Children.Add(add);
        add.Click += (_, _) => AddPair();
        source.SelectionChanged += (_, _) => Reset();
        Reset();

        void Reset()
        {
            keys.Clear();
            pairs.Children.Clear();
            add.IsEnabled = leftColumns.Count > 0 && source.SelectedItem is TableDocument { Table.Columns.Count: > 0 };
            if (add.IsEnabled)
                AddPair();
        }

        void AddPair()
        {
            var rightColumns = ((TableDocument)source.SelectedItem!).Table.Columns;
            var leftIndex = FirstAvailable(leftColumns, keys.Select(key => key.Left.SelectedItem as string));
            var rightIndex = FirstAvailable(rightColumns, keys.Select(key => key.Right.SelectedItem as string),
                leftIndex >= 0 ? leftColumns[leftIndex] : null);
            if (leftIndex < 0 || rightIndex < 0)
            {
                _viewModel.SetStatus("Для следующей пары нужны свободные столбцы в обеих таблицах");
                return;
            }

            var left = Track(Picker(leftColumns, leftIndex));
            var right = Track(Picker(rightColumns, rightIndex));
            var pair = (left, right);
            var row = NewFields();
            row.Spacing = 5;
            AddField(row, "Ключ текущей таблицы", left);
            AddField(row, "Ключ второй таблицы", right);
            var remove = new Button { Content = "Удалить пару" };
            remove.Click += (_, _) =>
            {
                keys.Remove(pair);
                pairs.Children.Remove(row);
                _viewModel.DismissPreview();
            };
            row.Children.Add(remove);
            keys.Add(pair);
            pairs.Children.Add(row);
            _viewModel.DismissPreview();
        }
    }

    private static int FirstAvailable(IReadOnlyList<string> columns, IEnumerable<string?> selected, string? preferred = null)
    {
        var used = selected.ToHashSet(StringComparer.Ordinal);
        var first = -1;
        for (var i = 0; i < columns.Count; i++)
        {
            if (used.Contains(columns[i]))
                continue;
            if (columns[i] == preferred)
                return i;
            if (first < 0)
                first = i;
        }
        return first;
    }

    private ComboBox CulturePicker() => Track(Picker(new Choice<string>[]
    {
        new("ru-RU", "Русский (1,25)"), new("en-US", "Английский (1.25)")
    }));

    private ComboBox Track(ComboBox picker)
    {
        picker.SelectionChanged += (_, _) => _viewModel.DismissPreview();
        return picker;
    }

    private TextBox Track(TextBox input)
    {
        input.TextChanged += (_, _) => _viewModel.DismissPreview();
        return input;
    }
}
