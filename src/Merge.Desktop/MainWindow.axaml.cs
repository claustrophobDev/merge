using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Merge.Core;

namespace Merge.Desktop;

public sealed partial class MainWindow : Window
{
    private static readonly FilePickerFileType[] FileTypes =
    [
        new("Книга Excel") { Patterns = ["*.xlsx"] },
        new("Таблица CSV") { Patterns = ["*.csv"] },
        new("Данные JSON") { Patterns = ["*.json"] }
    ];

    private readonly WorkspaceViewModel _viewModel;
    private IReadOnlyList<string> _shownColumns = [];
    private bool _closing;
    private bool _confirmingClose;

    internal string[] StartupFiles { get; init; } = [];

    public MainWindow() : this(new WorkspaceViewModel(new WorkspaceStore(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Merge", "workspace.db"))))
    {
    }

    public MainWindow(WorkspaceViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.TableChanged += RefreshGrid;
        _viewModel.ActiveChanged += ActiveChanged;
        _viewModel.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName is nameof(WorkspaceViewModel.CanEdit) or nameof(WorkspaceViewModel.IsReady))
                UpdateScenarioButtons();
        };

        OperationPicker.ItemsSource = Enum.GetValues<OperationKind>()
            .Select(kind => new Choice<OperationKind>(kind, OperationNames.Name(kind))).ToArray();
        OperationPicker.SelectedIndex = 0;
        UpdateScenarioButtons();
        UpdateThemeButton();

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, DropFiles);
        KeyDown += Shortcuts;
        Closing += WindowClosing;
        Opened += async (_, _) =>
        {
            await _viewModel.InitializeAsync();
            UpdateThemeButton();
            if (StartupFiles.Length > 0 && !_closing)
                await OpenFilesAsync(StartupFiles);
        };
    }

    private async void OpenClicked(object? sender, RoutedEventArgs e) => await PickFilesAsync();
    private async void ExportClicked(object? sender, RoutedEventArgs e) => await ExportAsync();
    private async void UndoClicked(object? sender, RoutedEventArgs e) => await _viewModel.UndoAsync();
    private async void ApplyClicked(object? sender, RoutedEventArgs e) => await _viewModel.ApplyAsync();
    private async void CancelClicked(object? sender, RoutedEventArgs e) => await _viewModel.CancelAsync();
    private void DismissPreviewClicked(object? sender, RoutedEventArgs e) => _viewModel.DismissPreview();
    private void ThemeClicked(object? sender, RoutedEventArgs e) => ToggleTheme();
    private async void CloseFileClicked(object? sender, RoutedEventArgs e) => await CloseFileAsync();
    private async void SearchClicked(object? sender, RoutedEventArgs e) => await _viewModel.SearchAsync(SearchBox.Text ?? "");
    private void ClearSearchClicked(object? sender, RoutedEventArgs e) => ClearSearch();
    private void ScenarioSelected(object? sender, SelectionChangedEventArgs e) => UpdateScenarioButtons();
    private async void RunScenarioClicked(object? sender, RoutedEventArgs e) => await RunScenarioAsync();
    private async void ScenarioDoubleTapped(object? sender, TappedEventArgs e) => await RunScenarioAsync();

    private async void ImportAgainClicked(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Active is { } document)
            await OpenFilesAsync([document.Path], document.Options);
    }

    private async void SearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await _viewModel.SearchAsync(SearchBox.Text ?? "");
    }

    private async void Shortcuts(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsBusy)
                await _viewModel.CancelAsync();
            else if (_viewModel.HasPreview)
                _viewModel.DismissPreview();
            else
                ClearSearch();
            return;
        }

        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.T)
        {
            e.Handled = true;
            ToggleTheme();
            return;
        }
        if (e.KeyModifiers != KeyModifiers.Control || !_viewModel.IsReady)
            return;

        switch (e.Key)
        {
            case Key.O:
                e.Handled = true;
                await PickFilesAsync();
                break;
            case Key.S:
                e.Handled = true;
                await ExportAsync();
                break;
            case Key.F when _viewModel.HasTable:
                e.Handled = true;
                SearchBox.Focus();
                SearchBox.SelectAll();
                break;
            case Key.Z when e.Source is not TextBox:
                e.Handled = true;
                await _viewModel.UndoAsync();
                break;
            case Key.W:
                e.Handled = true;
                await CloseFileAsync();
                break;
        }
    }

    private async void WindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing)
            return;
        if (_confirmingClose)
        {
            e.Cancel = true;
            return;
        }
        if (!_viewModel.IsBusy && !_viewModel.Documents.Any(document => document.HasUnexportedChanges))
            return;

        e.Cancel = true;
        _confirmingClose = true;
        try
        {
            await _viewModel.CancelAsync();
            if (_viewModel.Documents.Any(document => document.HasUnexportedChanges) &&
                !await DialogAsync("Закрыть Merge?", "Есть таблицы с изменениями без экспорта.", null, "Закрыть"))
                return;
            _closing = true;
            Close();
        }
        finally
        {
            _confirmingClose = false;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = _viewModel.IsReady && e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropFiles(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_viewModel.IsReady && e.DataTransfer.TryGetFiles() is { } files)
            await OpenFilesAsync(files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray());
    }

    private async Task PickFilesAsync()
    {
        if (!_viewModel.IsReady)
            return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Открыть таблицы",
                AllowMultiple = true,
                FileTypeFilter = [new("Таблицы") { Patterns = ["*.xlsx", "*.csv", "*.json"] }, .. FileTypes]
            });
            await OpenFilesAsync(files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray());
        }
        catch (Exception error)
        {
            _viewModel.SetStatus($"Ошибка открытия. {error.Message}");
        }
    }

    private async Task OpenFilesAsync(string[] paths, TableFileOptions? initial = null)
    {
        if (!_viewModel.IsReady)
            return;
        foreach (var path in paths)
        {
            if (_closing || _confirmingClose)
                return;
            if (!TableFiles.IsSupported(path))
            {
                _viewModel.SetStatus($"Формат файла «{Path.GetFileName(path)}» не поддерживается");
                continue;
            }
            var options = await AskImportOptionsAsync(path, initial);
            if (options is null)
            {
                if (_viewModel.Status == "Отменено")
                    return;
                continue;
            }
            if (!await _viewModel.ImportAsync(path, options) && _viewModel.Status == "Отменено")
                return;
        }
    }

    private async Task<TableFileOptions?> AskImportOptionsAsync(string path, TableFileOptions? initial)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var fields = NewFields();
        var header = new CheckBox
        {
            Content = extension == ".json" ? "Первая строка массива содержит заголовки" : "Первая строка содержит заголовки",
            IsChecked = initial?.HasHeader ?? extension != ".json"
        };
        ComboBox? sheet = null;
        ComboBox? encoding = null;
        ComboBox? delimiter = null;
        if (extension == ".xlsx")
        {
            var sheets = await _viewModel.GetSheetsAsync(path);
            if (sheets is null || _closing)
                return null;
            if (sheets.Length == 0)
            {
                _viewModel.SetStatus("Книга Excel не содержит доступных листов");
                return null;
            }
            sheet = Picker(sheets, initial?.Sheet is { } current ? Math.Max(0, Array.IndexOf(sheets, current)) : 0);
            AddField(fields, "Лист Excel", sheet);
        }
        else if (extension == ".csv")
            (encoding, delimiter) = AddCsvFields(fields, import: true, initial);
        else
            fields.Children.Add(Hint("У массива объектов названия столбцов берутся из ключей."));
        fields.Children.Add(header);

        if (!await DialogAsync("Импорт таблицы", Path.GetFileName(path), fields, "Открыть"))
            return null;
        return new(header.IsChecked == true, delimiter is null ? ";" : ChoiceValue(delimiter, ";"),
            encoding?.SelectedItem as string ?? "UTF-8", sheet?.SelectedItem as string);
    }

    private async Task ExportAsync()
    {
        if (!_viewModel.CanExport)
            return;
        var fields = NewFields();
        var formats = Picker(new[] { "XLSX", "CSV", "JSON" });
        var header = new CheckBox { Content = "Записать заголовки", IsChecked = true };
        var csv = NewFields();
        var (encoding, delimiter) = AddCsvFields(csv, import: false);
        csv.IsVisible = false;
        formats.SelectionChanged += (_, _) =>
        {
            csv.IsVisible = formats.SelectedIndex == 1;
            header.Content = formats.SelectedIndex == 2 ? "Записать строки как объекты с именами полей" : "Записать заголовки";
        };
        AddField(fields, "Формат", formats);
        fields.Children.Add(csv);
        fields.Children.Add(header);
        if (!await DialogAsync("Экспорт таблицы", _viewModel.Active!.Title, fields, "Выбрать путь…"))
            return;

        var extension = "." + ((string)formats.SelectedItem!).ToLowerInvariant();
        var baseName = Path.GetFileNameWithoutExtension(_viewModel.Active.Path);
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Сохранить результат",
                SuggestedFileName = $"{baseName}-результат{extension}",
                DefaultExtension = extension[1..],
                FileTypeChoices = [FileTypes[formats.SelectedIndex]],
                ShowOverwritePrompt = false
            });
            if (file?.TryGetLocalPath() is not { } path)
                return;
            if (string.IsNullOrEmpty(Path.GetExtension(path)))
                path += extension;
            if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            {
                _viewModel.SetStatus($"Имя файла должно заканчиваться на {extension}");
                return;
            }

            var exists = File.Exists(path);
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var isSource = _viewModel.Documents.Any(document => string.Equals(
                Path.GetFullPath(document.Path), Path.GetFullPath(path), pathComparison));
            if ((exists || isSource) && !await DialogAsync(isSource ? "Перезаписать исходный файл?" : "Заменить существующий файл?",
                    path, null, "Перезаписать"))
                return;

            await _viewModel.ExportAsync(path, new(header.IsChecked == true,
                ChoiceValue(delimiter, ";"), (string)encoding.SelectedItem!), exists || isSource);
        }
        catch (Exception error)
        {
            _viewModel.SetStatus($"Ошибка экспорта. {error.Message}");
        }
    }

    private async Task CloseFileAsync()
    {
        if (!_viewModel.CanEdit)
            return;
        var document = _viewModel.Active!;
        if (document.HasUnexportedChanges && !await DialogAsync("Закрыть таблицу?",
                $"В таблице «{document.Title}» есть изменения без экспорта.", null, "Закрыть"))
            return;
        _viewModel.CloseActive();
    }

    private async void SaveScenarioClicked(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanSaveScenario)
            return;
        var name = new TextBox { PlaceholderText = "Например, Сравнение поставщиков", MaxLength = 100 };
        AutomationProperties.SetName(name, "Имя сценария");
        var count = _viewModel.Active!.Steps.Count;
        if (!await DialogAsync("Сохранить сценарий", $"Шагов в текущей таблице: {count}", name, "Сохранить"))
            return;
        var title = name.Text?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            _viewModel.SetStatus("Введите имя сценария");
            return;
        }
        var existing = _viewModel.Scenarios.FirstOrDefault(scenario => string.Equals(scenario.Name, title, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && !await DialogAsync("Заменить сценарий?", existing.Name, null, "Заменить"))
            return;
        if (await _viewModel.SaveScenarioAsync(existing?.Name ?? title, existing is not null))
            ScenarioList.SelectedItem = _viewModel.Scenarios.FirstOrDefault(scenario =>
                string.Equals(scenario.Name, title, StringComparison.OrdinalIgnoreCase));
    }

    private async void DeleteScenarioClicked(object? sender, RoutedEventArgs e)
    {
        if (ScenarioList.SelectedItem is SavedScenario scenario &&
            await DialogAsync("Удалить сценарий?", scenario.Name, null, "Удалить"))
            await _viewModel.DeleteScenarioAsync(scenario);
    }

    private async Task RunScenarioAsync()
    {
        if (!_viewModel.CanEdit || ScenarioList.SelectedItem is not SavedScenario scenario)
            return;
        var sources = scenario.Operations.Select(operation => operation.Source).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        var fields = NewFields();
        var steps = string.Join(Environment.NewLine, scenario.Operations.Select((operation, index) =>
            $"{index + 1}. {OperationNames.Name(operation.Kind)}"));
        fields.Children.Add(Hint(steps));
        var otherTables = OtherDocuments();
        if (sources.Length > 0 && otherTables.Length == 0)
        {
            _viewModel.SetStatus("Откройте дополнительные таблицы для этого сценария");
            return;
        }

        var inputs = new Dictionary<string, ComboBox>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var picker = Picker(otherTables, Array.FindIndex(otherTables, document => document.Title == source));
            AddField(fields, $"Таблица для «{source}»", picker);
            inputs.Add(source, picker);
        }
        if (!await DialogAsync("Запуск сценария", scenario.Name, fields, "Предпросмотр"))
            return;
        if (inputs.Values.Any(input => input.SelectedItem is not TableDocument))
        {
            _viewModel.SetStatus("Выберите таблицу для каждого источника сценария");
            return;
        }
        await _viewModel.PreviewAsync(scenario.Name, scenario.Operations,
            inputs.ToDictionary(input => input.Key, input => (TableDocument)input.Value.SelectedItem!));
    }

    private void UpdateScenarioButtons()
    {
        var hasScenario = ScenarioList.SelectedItem is SavedScenario;
        RunScenarioButton.IsEnabled = hasScenario && _viewModel.CanEdit;
        DeleteScenarioButton.IsEnabled = hasScenario && _viewModel.IsReady;
    }

    private void ClearSearch()
    {
        SearchBox.Text = "";
        _viewModel.ClearSearch();
    }

    private void ActiveChanged()
    {
        SearchBox.Text = "";
        BuildOperationEditor();
    }

    private TableDocument[] OtherDocuments() => _viewModel.Documents.Where(document => document != _viewModel.Active).ToArray();

    private void RefreshGrid()
    {
        var table = _viewModel.VisibleTable;
        var columns = table?.Columns ?? [];
        if (!_shownColumns.SequenceEqual(columns, StringComparer.Ordinal))
        {
            TableGrid.ItemsSource = null;
            TableGrid.Columns.Clear();
            for (var i = 0; i < columns.Count; i++)
            {
                TableGrid.Columns.Add(new DataGridTextColumn
                {
                    Header = columns[i],
                    Width = new(Math.Clamp(44 + columns[i].Length * 7, 128, 300)),
                    Binding = new ReflectionBinding($"[{i}]") { Converter = CellText.Instance }
                });
            }
            _shownColumns = columns;
        }
        TableGrid.ItemsSource = table?.Rows;
        EmptyRows.IsVisible = table is { Rows.Count: 0 };
    }

    private void ToggleTheme()
    {
        Application.Current!.RequestedThemeVariant = ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
        UpdateThemeButton();
    }

    private void UpdateThemeButton() => ThemeButton.Content = ActualThemeVariant == ThemeVariant.Dark ? "Светлая тема" : "Тёмная тема";

    private async Task<bool> DialogAsync(string title, string details, Control? fields, string action)
    {
        var panel = NewFields();
        panel.Margin = new Thickness(18);
        panel.Children.Add(new TextBlock { Text = details, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        if (fields is not null)
            panel.Children.Add(fields);

        var confirm = new Button { Content = action, IsDefault = true };
        confirm.Classes.Add("accent");
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { cancel, confirm }
        };
        panel.Children.Add(buttons);

        var dialog = new Window
        {
            Title = title,
            Width = 460,
            MaxHeight = 640,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }
        };
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        if (fields is TextBox input)
            dialog.Opened += (_, _) => input.Focus();
        return await dialog.ShowDialog<bool>(this);
    }

    private static StackPanel NewFields() => new() { Spacing = 10 };

    private static TextBlock Hint(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        block.Classes.Add("muted");
        return block;
    }

    private static ComboBox Picker<T>(IReadOnlyList<T> values, int selected = 0)
    {
        var picker = new ComboBox { ItemsSource = values, SelectedIndex = selected };
        picker.Classes.Add("editor");
        return picker;
    }

    private static void AddField(Panel parent, string label, Control control)
    {
        AutomationProperties.SetName(control, label);
        parent.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children = { new TextBlock { Text = label, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, control }
        });
    }

    private static (ComboBox Encoding, ComboBox Delimiter) AddCsvFields(
        Panel fields, bool import, TableFileOptions? initial = null)
    {
        var encodings = TableFiles.EncodingNames;
        var encoding = Picker(encodings, Math.Max(0, Array.IndexOf(encodings.ToArray(), initial?.Encoding)));
        var delimiter = DelimiterPicker(initial?.Delimiter, import);
        AddField(fields, "Кодировка", encoding);
        AddField(fields, "Разделитель", delimiter);
        return (encoding, delimiter);
    }

    private static ComboBox DelimiterPicker(string? current, bool import)
    {
        Choice<string>[] values =
        [
            new(";", "Точка с запятой (;)"), new(",", "Запятая (,)"), new("\t", "Табуляция"), new("|", "Вертикальная черта (|)")
        ];
        if (import)
            values = [new(TableFiles.AutoDelimiter, "Определить автоматически"), .. values];
        return Picker(values, Math.Max(0, Array.FindIndex(values, item => item.Value == current)));
    }

    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class CellText : IValueConverter
    {
        public static CellText Instance { get; } = new();
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => TableData.Display(value);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
    }
}
