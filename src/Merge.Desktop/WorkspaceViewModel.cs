using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Merge.Core;

namespace Merge.Desktop;

public sealed class TableDocument(string title, string path, TableFileOptions options, TableData table)
{
    private const int UndoLimit = 12;
    private readonly List<(TableData Table, int Steps, long Version)> _undo = [];
    private readonly List<TableOperation> _steps = [];
    private long _nextVersion;
    private long _version;
    private long _exportedVersion;

    public string Title { get; } = title;
    public string Path { get; } = path;
    public TableFileOptions Options { get; } = options;
    public TableData Table { get; private set; } = table;
    public IReadOnlyList<TableOperation> Steps => _steps;
    public bool CanUndo => _undo.Count > 0;
    public bool HasUnexportedChanges => _version != _exportedVersion;
    public void MarkExported() => _exportedVersion = _version;

    public void Apply(TableData result, IReadOnlyCollection<TableOperation> steps)
    {
        _undo.Add((Table, _steps.Count, _version));
        if (_undo.Count > UndoLimit)
            _undo.RemoveAt(0);
        _steps.AddRange(steps);
        Table = result;
        _version = ++_nextVersion;
    }

    public void Undo()
    {
        var previous = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Table = previous.Table;
        _version = previous.Version;
        _steps.RemoveRange(previous.Steps, _steps.Count - previous.Steps);
    }

    public override string ToString() => Title;
}

public sealed class WorkspaceViewModel(WorkspaceStore store) : INotifyPropertyChanged
{
    private sealed record PendingPreview(string Action, OperationResult Result, TableOperation[] Steps);

    private TableDocument? _active;
    private PendingPreview? _preview;
    private TableData? _search;
    private CancellationTokenSource? _work;
    private TaskCompletionSource? _idle;
    private bool _cancelRequested;
    private bool _storeReady;
    private string _status = "Готово";
    private string _workStatus = "";
    private double _percent;
    private bool _indeterminate = true;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? TableChanged;
    public event Action? ActiveChanged;

    public ObservableCollection<TableDocument> Documents { get; } = [];
    public ObservableCollection<SavedScenario> Scenarios { get; } = [];
    public ObservableCollection<HistoryEntry> History { get; } = [];

    public TableDocument? Active
    {
        get => _active;
        set
        {
            if (ReferenceEquals(_active, value))
                return;
            _active = value;
            _preview = null;
            _search = null;
            Changed(nameof(Active));
            RefreshTable(resetEditor: true);
        }
    }

    public TableData? CurrentTable => _preview?.Result.Table ?? Active?.Table;
    public TableData? VisibleTable => _search ?? CurrentTable;
    public bool HasTable => Active is not null;
    public bool HasPreview => _preview is not null;
    public bool IsBusy => _work is not null;
    public bool IsReady => !IsBusy;
    public bool CanCancel => IsBusy && !_cancelRequested;
    public bool CanEdit => HasTable && !IsBusy;
    public bool CanExport => CanEdit && !HasPreview;
    public bool CanUndo => CanEdit && Active!.CanUndo;
    public bool CanApply => CanEdit && HasPreview;
    public bool CanSaveScenario => CanEdit && _storeReady && Active!.Steps.Count > 0;
    public string Title => Active?.Title ?? "Рабочая область";
    public string Counters => VisibleTable is { } table
        ? $"{table.Rows.Count:N0} строк{(_search is null ? "" : $" из {CurrentTable!.Rows.Count:N0}")}  ·  {table.Columns.Count:N0} столбцов"
        : "Нет открытых таблиц";
    public string PreviewStatus => _preview is { } preview
        ? $"{preview.Action}   ·   {Active!.Table.Rows.Count:N0} → {preview.Result.Table.Rows.Count:N0} строк" +
          (preview.Result.Warnings == 0 ? "" : $"   ·   предупреждений {preview.Result.Warnings:N0}")
        : "";
    public string Status => _status;
    public string WorkStatus => _workStatus;
    public double Percent => _percent;
    public bool IsIndeterminate => _indeterminate;

    public Task InitializeAsync() => RunAsync("Рабочая область", "", (_, _) =>
    {
        store.Initialize();
        return Task.FromResult((store.LoadScenarios(), store.LoadHistory()));
    }, state =>
    {
        _storeReady = true;
        foreach (var scenario in state.Item1)
            Scenarios.Add(scenario);
        foreach (var entry in state.Item2)
            History.Add(entry);
    }, log: false, describe: _ => "Готово");

    public async Task<string[]?> GetSheetsAsync(string path)
    {
        string[]? sheets = null;
        await RunAsync("Чтение списка листов", Path.GetFileName(path), (token, _) =>
            Task.FromResult(TableFiles.ReadSheets(path, token)), result => sheets = result, log: false);
        return sheets;
    }

    public Task<bool> ImportAsync(string path, TableFileOptions options) =>
        RunAsync("Импорт", Path.GetFileName(path), (token, progress) => TableFiles.ReadAsync(path, options, token, progress),
            table =>
            {
                var name = Path.GetFileName(path);
                if (options.Sheet is not null)
                    name = $"{name} [{options.Sheet}]";
                var title = TableData.UniqueName(name, 0,
                    new HashSet<string>(Documents.Select(document => document.Title), StringComparer.OrdinalIgnoreCase));
                var document = new TableDocument(title, path, options, table);
                Documents.Add(document);
                Active = document;
            }, rows: table => table.Rows.Count, describe: _ => "Файл открыт");

    public Task<bool> ExportAsync(string path, TableFileOptions options, bool overwrite)
    {
        if (!CanExport)
            return Task.FromResult(false);
        var document = Active!;
        var table = document.Table;
        return RunAsync("Экспорт", document.Title, async (token, progress) =>
        {
            await TableFiles.WriteAsync(path, table, options, overwrite, token, progress).ConfigureAwait(false);
            return table.Rows.Count;
        }, _ => document.MarkExported(), rows: count => count, describe: _ => $"Сохранено в {Path.GetFileName(path)}");
    }

    public Task<bool> PreviewAsync(string action, IReadOnlyList<TableOperation> steps,
        IReadOnlyDictionary<string, TableDocument>? sources = null)
    {
        if (!CanEdit)
            return Task.FromResult(false);
        DismissPreview();
        var document = Active!;
        var original = document.Table;
        var inputs = sources?.ToDictionary(item => item.Key, item => item.Value.Table);
        var revised = steps.Select(step => step.Source is { } key && sources is not null && sources.TryGetValue(key, out var source)
            ? step with { Source = source.Title }
            : step).ToArray();
        return RunAsync(action, document.Title, (token, progress) =>
        {
            var current = original;
            var warnings = 0;
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                TableData? other = null;
                if (step.Source is not null && (inputs is null || !inputs.TryGetValue(step.Source, out other)))
                    throw new InvalidDataException($"Выберите таблицу для источника «{step.Source}».");
                try
                {
                    var result = TableOperations.Run(current, step, other, token, progress);
                    current = result.Table;
                    warnings += result.Warnings;
                }
                catch (InvalidDataException error) when (steps.Count > 1)
                {
                    throw new InvalidDataException($"Шаг {i + 1} ({OperationNames.Name(step.Kind)}). {error.Message}", error);
                }
            }
            return Task.FromResult(new OperationResult(current, warnings));
        }, result =>
        {
            _preview = new(action, result, revised);
            _search = null;
            RefreshTable();
        }, log: false, describe: _ => "Предпросмотр готов");
    }

    public Task ApplyAsync()
    {
        if (!CanApply)
            return Task.CompletedTask;
        var document = Active!;
        var preview = _preview!;
        return RunAsync(preview.Action, document.Title, (_, _) => Task.FromResult(preview.Result.Table.Rows.Count),
            _ =>
            {
                document.Apply(preview.Result.Table, preview.Steps);
                ResetResult();
            }, rows: count => count,
            describe: _ => preview.Result.Warnings == 0 ? "Применено" : $"Применено, предупреждений {preview.Result.Warnings:N0}");
    }

    public void DismissPreview()
    {
        if (_preview is null)
            return;
        _preview = null;
        _search = null;
        RefreshTable();
    }

    public Task UndoAsync()
    {
        if (!CanUndo)
            return Task.CompletedTask;
        var document = Active!;
        return RunAsync("Отмена действия", document.Title, (_, _) => Task.FromResult(document),
            result =>
            {
                result.Undo();
                ResetResult();
            }, rows: result => result.Table.Rows.Count, describe: _ => "Восстановлена предыдущая версия");
    }

    public Task SearchAsync(string text)
    {
        if (!CanEdit)
            return Task.CompletedTask;
        if (string.IsNullOrEmpty(text))
        {
            ClearSearch();
            return Task.CompletedTask;
        }
        var table = CurrentTable!;
        return RunAsync("Поиск", Active!.Title, (token, progress) =>
            Task.FromResult(TableOperations.Run(table, new(OperationKind.Filter, Value: text), token: token, progress: progress).Table),
            result =>
            {
                _search = result;
                RefreshTable();
            }, log: false, describe: result => $"Найдено {result.Rows.Count:N0} строк");
    }

    public void ClearSearch()
    {
        if (_search is null || IsBusy)
            return;
        _search = null;
        RefreshTable();
        SetStatus("Поиск сброшен");
    }

    public void CloseActive()
    {
        if (!CanEdit)
            return;
        var document = Active!;
        var index = Documents.IndexOf(document);
        Documents.Remove(document);
        Active = Documents.Count == 0 ? null : Documents[Math.Min(index, Documents.Count - 1)];
    }

    public Task<bool> SaveScenarioAsync(string name, bool replace)
    {
        if (!CanSaveScenario)
            return Task.FromResult(false);
        var scenario = new SavedScenario(name, Active!.Steps.ToArray());
        return RunAsync("Сохранение сценария", name, (_, _) =>
        {
            store.SaveScenario(scenario, replace);
            return Task.FromResult(store.LoadScenarios());
        }, UpdateScenarios, describe: _ => "Сценарий сохранён");
    }

    public Task<bool> DeleteScenarioAsync(SavedScenario scenario) =>
        RunAsync("Удаление сценария", scenario.Name, (_, _) =>
        {
            store.DeleteScenario(scenario.Name);
            return Task.FromResult(store.LoadScenarios());
        }, UpdateScenarios, describe: _ => "Сценарий удалён");

    public Task Cancel()
    {
        if (_work is null)
            return Task.CompletedTask;
        if (!_cancelRequested)
        {
            _cancelRequested = true;
            _work.Cancel();
            _workStatus = "Отмена обработки…";
            Changed(nameof(WorkStatus), nameof(CanCancel));
        }
        return _idle!.Task;
    }

    public void SetStatus(string message)
    {
        _status = message;
        Changed(nameof(Status));
    }

    private async Task<bool> RunAsync<T>(string action, string title,
        Func<CancellationToken, IProgress<WorkProgress>, Task<T>> work, Action<T> accept,
        bool log = true, Func<T, int?>? rows = null, Func<T, string>? describe = null)
    {
        if (IsBusy)
            return false;
        using var cancellation = new CancellationTokenSource();
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _work = cancellation;
        _idle = idle;
        _cancelRequested = false;
        ShowProgress(new(action));
        RefreshAvailability();
        var uiProgress = new Progress<WorkProgress>(value =>
        {
            if (ReferenceEquals(_work, cancellation) && !_cancelRequested)
                ShowProgress(value);
        });
        try
        {
            var result = await Task.Run(() => work(cancellation.Token, new LimitedProgress(uiProgress)), cancellation.Token);
            accept(result);
            var message = describe?.Invoke(result) ?? "Готово";
            if (log)
                await AddHistoryAsync(action, title, rows?.Invoke(result), message);
            else
                SetStatus(message);
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (log)
                await AddHistoryAsync(action, title, null, "Отменено");
            else
                SetStatus("Отменено");
            return false;
        }
        catch (Exception error)
        {
            await AddHistoryAsync(action, title, null, $"Ошибка. {error.Message}");
            return false;
        }
        finally
        {
            _work = null;
            _idle = null;
            RefreshAvailability();
            idle.SetResult();
        }
    }

    private async Task AddHistoryAsync(string action, string title, int? rows, string message)
    {
        SetStatus(message);
        var entry = new HistoryEntry(DateTimeOffset.Now, action, title, rows, message);
        History.Insert(0, entry);
        if (History.Count > 150)
            History.RemoveAt(History.Count - 1);
        if (!_storeReady)
            return;
        try
        {
            await Task.Run(() => store.AddHistory(entry));
        }
        catch (Exception error)
        {
            SetStatus($"Ошибка записи журнала. {error.Message}");
        }
    }

    private void UpdateScenarios(IReadOnlyList<SavedScenario> scenarios)
    {
        Scenarios.Clear();
        foreach (var scenario in scenarios)
            Scenarios.Add(scenario);
    }

    private void ShowProgress(WorkProgress progress)
    {
        _workStatus = progress.Total is { } total
            ? $"{progress.Stage} · {progress.Done:N0} из {total:N0}"
            : progress.Done > 0 ? $"{progress.Stage} · {progress.Done:N0} строк" : progress.Stage;
        _indeterminate = progress.Total is null;
        _percent = progress.Total is > 0 ? 100d * progress.Done / progress.Total.Value : 0;
        Changed(nameof(WorkStatus), nameof(IsIndeterminate), nameof(Percent));
    }

    private void RefreshTable(bool resetEditor = false)
    {
        Changed(nameof(Title), nameof(Counters), nameof(HasPreview), nameof(PreviewStatus));
        RefreshAvailability();
        if (resetEditor)
            ActiveChanged?.Invoke();
        TableChanged?.Invoke();
    }

    private void ResetResult()
    {
        _preview = null;
        _search = null;
        RefreshTable(resetEditor: true);
    }

    private void RefreshAvailability() => Changed(nameof(HasTable), nameof(IsBusy), nameof(IsReady),
        nameof(CanCancel), nameof(CanEdit), nameof(CanExport), nameof(CanUndo), nameof(CanApply), nameof(CanSaveScenario));

    private void Changed(params string[] names)
    {
        foreach (var name in names)
            PropertyChanged?.Invoke(this, new(name));
    }

    private sealed class LimitedProgress(IProgress<WorkProgress> target) : IProgress<WorkProgress>
    {
        private long _last;
        private string? _stage;

        public void Report(WorkProgress value)
        {
            if (value.Stage == _stage && Stopwatch.GetElapsedTime(_last).TotalMilliseconds < 120)
                return;
            _last = Stopwatch.GetTimestamp();
            _stage = value.Stage;
            target.Report(value);
        }
    }
}
