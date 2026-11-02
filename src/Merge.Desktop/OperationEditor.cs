using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Merge.Core;

namespace Merge.Desktop;

public sealed partial class MainWindow
{
    private Func<TableOperation>? _readOperation;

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
        var source = OtherDocuments().FirstOrDefault(document => document.Title == operation.Source);
        var inputs = source is null ? null : new Dictionary<string, TableDocument> { [source.Title] = source };
        if (await _viewModel.PreviewAsync(OperationNames.Name(operation.Kind), [operation], inputs))
            SearchBox.Text = "";
    }

    private void BuildOperationEditor()
    {
        OperationFields.Children.Clear();
        _readOperation = OperationPicker.SelectedItem is Choice<OperationKind> operation && _viewModel.Active is { } document
            ? AddOperationFields(operation.Value, document.Table.Columns)
            : null;
    }

    private Func<TableOperation> AddOperationFields(OperationKind kind, IReadOnlyList<string> columns)
    {
        var fields = OperationFields;
        switch (kind)
        {
            case OperationKind.Join:
            case OperationKind.Append:
                var source = Field("Вторая таблица", Picker(OtherDocuments()));
                if (source.ItemCount == 0)
                {
                    AddHint("Откройте ещё одну таблицу, чтобы использовать эту операцию.");
                    return () => new(kind);
                }
                if (kind == OperationKind.Append)
                {
                    AddHint("Строки второй таблицы добавятся снизу. Столбцы сопоставляются по именам.");
                    return () => new(kind, Source: SourceTitle());
                }

                var join = Field("Вид объединения", Picker<Choice<JoinKind>>(
                    [new(JoinKind.Left, "Левое"), new(JoinKind.Inner, "Внутреннее"), new(JoinKind.Full, "Полное")]));
                var pairs = AddJoinKeys(columns, source);
                AddHint("Пустые ключи пропускаются при поиске совпадений. Повторяющиеся ключи дают все пары.");
                return () => new(kind, pairs.Select(pair => pair.Left.SelectedItem).OfType<string>().ToArray(),
                    OtherColumns: pairs.Select(pair => pair.Right.SelectedItem).OfType<string>().ToArray(),
                    Source: SourceTitle(), Join: ChoiceValue(join, JoinKind.Left));

                string? SourceTitle() => (source.SelectedItem as TableDocument)?.Title;

            case OperationKind.Deduplicate:
            case OperationKind.Trim:
            case OperationKind.Replace:
                var chosenColumns = Field("Столбцы", new ListBox
                {
                    ItemsSource = columns, SelectionMode = SelectionMode.Multiple, MaxHeight = 166
                });
                AddHint("Если ничего не выбрано, используются все столбцы.");
                if (kind == OperationKind.Deduplicate)
                    AddHint("В каждой группе одинаковых строк сохраняется первая.");
                if (kind != OperationKind.Replace)
                    return () => new(kind, SelectedColumns());

                var find = Field("Искать", new TextBox());
                var replacement = Field("Заменить на", new TextBox());
                AddHint("Поиск учитывает регистр. Пустая замена удаляет найденный текст.");
                return () => new(kind, SelectedColumns(), Value: find.Text, Replacement: replacement.Text);

                string[] SelectedColumns() => chosenColumns.SelectedItems!.OfType<string>().ToArray();

            case OperationKind.Filter:
                return AddFilterFields(columns);

            case OperationKind.Sort:
                var sortColumn = Column();
                var sort = Field("Порядок", Picker<string>(["По возрастанию", "По убыванию"]));
                AddHint("Текст сортируется как текст. Для числовой сортировки CSV измените тип столбца.");
                return () => new(kind, SingleColumn(sortColumn), Descending: sort.SelectedIndex == 1);

            case OperationKind.Rename:
                var renameColumn = Column();
                var name = Field("Новое название", new TextBox());
                return () => new(kind, SingleColumn(renameColumn), Value: name.Text);

            case OperationKind.Delete:
                var deleteColumn = Column();
                return () => new(kind, SingleColumn(deleteColumn));

            case OperationKind.Move:
                var movedColumn = Column();
                var position = Field("Новая позиция", new NumericUpDown
                {
                    Minimum = 1, Maximum = Math.Max(1, columns.Count), Value = 1, FormatString = "0"
                });
                return () => new(kind, SingleColumn(movedColumn), Position: (int)(position.Value ?? 1));

            case OperationKind.Convert:
                var convertedColumn = Column();
                var type = Field("Новый тип", Picker<Choice<ColumnType>>(
                [
                    new(ColumnType.Text, "Текст"), new(ColumnType.Integer, "Целое число"),
                    new(ColumnType.Decimal, "Дробное число"), new(ColumnType.Date, "Дата"),
                    new(ColumnType.Boolean, "Логическое значение")
                ]));
                var conversionCulture = Field("Формат чисел и дат", CulturePicker());
                var keepInvalid = new CheckBox { Content = "Оставить значения с ошибками", IsChecked = true };
                keepInvalid.IsCheckedChanged += (_, _) => _viewModel.DismissPreview();
                fields.Children.Add(keepInvalid);
                AddHint("Для артикулов и кодов с ведущими нулями используйте тип «Текст».");
                return () => new(kind, SingleColumn(convertedColumn), Type: ChoiceValue(type, ColumnType.Text),
                    Culture: ChoiceValue(conversionCulture, "ru-RU"), KeepInvalid: keepInvalid.IsChecked ?? true);

            case OperationKind.MinimumPrice:
                var key = Field("Артикул или идентификатор", Picker(columns));
                var price = Field("Столбец цены", Picker(columns, columns.Count > 1 ? 1 : 0));
                var priceCulture = Field("Формат чисел", CulturePicker());
                AddHint("Сохраняется самое дешёвое предложение для каждого артикула. При равных ценах сохраняется первое.");
                return () => new(kind, [.. SingleColumn(key), .. SingleColumn(price)], Culture: ChoiceValue(priceCulture, "ru-RU"));

            case OperationKind.RemoveBlankRows:
                AddHint("Удаляются строки, в которых все ячейки пустые или состоят из пробелов.");
                return () => new(kind);

            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        T Field<T>(string label, T control) where T : Control => EditField(fields, label, control);
        ComboBox Column() => Field("Столбец", Picker(columns));
        void AddHint(string text) => fields.Children.Add(Hint(text));
    }

    private Func<TableOperation> AddFilterFields(IReadOnlyList<string> columns)
    {
        var fields = OperationFields;
        var column = EditField(fields, "Столбец", Picker<Choice<string?>>(
            [new(null, "Все столбцы"), .. columns.Select(name => new Choice<string?>(name, name))]));
        var condition = EditField(fields, "Условие", Picker<Choice<FilterKind>>(
        [
            new(FilterKind.Contains, "Содержит"), new(FilterKind.Equals, "Равно"),
            new(FilterKind.IsBlank, "Пусто"), new(FilterKind.IsNotBlank, "Заполнено"),
            new(FilterKind.Greater, "Больше числа"), new(FilterKind.Less, "Меньше числа")
        ]));
        var valueField = NewFields();
        var value = EditField(valueField, "Значение", new TextBox());
        fields.Children.Add(valueField);
        var cultureField = NewFields();
        var culture = EditField(cultureField, "Формат чисел", CulturePicker());
        fields.Children.Add(cultureField);
        cultureField.IsVisible = false;
        condition.SelectionChanged += (_, _) =>
        {
            var filter = ChoiceValue(condition, FilterKind.Contains);
            valueField.IsVisible = filter is not (FilterKind.IsBlank or FilterKind.IsNotBlank);
            cultureField.IsVisible = filter is FilterKind.Greater or FilterKind.Less;
        };
        return () => new(OperationKind.Filter, ChoiceValue<string?>(column, null) is { } name ? [name] : [],
            Value: value.Text, Filter: ChoiceValue(condition, FilterKind.Contains), Culture: ChoiceValue(culture, "ru-RU"));
    }

    private List<(ComboBox Left, ComboBox Right)> AddJoinKeys(IReadOnlyList<string> leftColumns, ComboBox source)
    {
        var keys = new List<(ComboBox Left, ComboBox Right)>();
        var fields = OperationFields;
        var pairs = NewFields();
        fields.Children.Add(Hint("Для составного ключа добавьте несколько пар столбцов."));
        fields.Children.Add(pairs);

        var add = new Button { Content = "Добавить пару столбцов" };
        fields.Children.Add(add);
        add.Click += (_, _) => AddPair();
        source.SelectionChanged += (_, _) => Reset();
        Reset();
        return keys;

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
            var leftIndex = AvailableColumn(leftColumns, keys.Select(key => key.Left.SelectedItem as string));
            var rightIndex = AvailableColumn(rightColumns, keys.Select(key => key.Right.SelectedItem as string),
                leftIndex >= 0 ? leftColumns[leftIndex] : null);
            if (leftIndex < 0 || rightIndex < 0)
            {
                _viewModel.SetStatus("Для следующей пары нужны свободные столбцы в обеих таблицах");
                return;
            }

            var row = new StackPanel { Spacing = 5 };
            var left = EditField(row, "Ключ текущей таблицы", Picker(leftColumns, leftIndex));
            var right = EditField(row, "Ключ второй таблицы", Picker(rightColumns, rightIndex));
            var remove = new Button { Content = "Удалить пару" };
            remove.Click += (_, _) =>
            {
                keys.Remove((left, right));
                pairs.Children.Remove(row);
                _viewModel.DismissPreview();
            };
            row.Children.Add(remove);
            keys.Add((left, right));
            pairs.Children.Add(row);
            _viewModel.DismissPreview();
        }
    }

    private static int AvailableColumn(IReadOnlyList<string> columns, IEnumerable<string?> selected, string? preferred = null)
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

    private static ComboBox CulturePicker() => Picker<Choice<string>>(
        [new("ru-RU", "Русский (1,25)"), new("en-US", "Английский (1.25)")]);

    private static T ChoiceValue<T>(ComboBox picker, T fallback) =>
        picker.SelectedItem is Choice<T> choice ? choice.Value : fallback;

    private static string[] SingleColumn(ComboBox picker) => picker.SelectedItem is string column ? [column] : [];

    private T EditField<T>(Panel fields, string label, T control) where T : Control
    {
        AddField(fields, label, control);
        switch (control)
        {
            case SelectingItemsControl choices:
                choices.SelectionChanged += (_, _) => _viewModel.DismissPreview();
                break;
            case TextBox text:
                text.TextChanged += (_, _) => _viewModel.DismissPreview();
                break;
            case NumericUpDown number:
                number.ValueChanged += (_, _) => _viewModel.DismissPreview();
                break;
        }
        return control;
    }
}
