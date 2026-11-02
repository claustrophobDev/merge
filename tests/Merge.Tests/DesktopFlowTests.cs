using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Merge.Core;
using Merge.Desktop;
using Microsoft.Data.Sqlite;

[assembly: AvaloniaTestApplication(typeof(Merge.Tests.TestAppBuilder))]

namespace Merge.Tests;

public sealed class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed class DesktopFlowTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("merge-ui-").FullName;

    [AvaloniaFact]
    public async Task PreviewCanBeAppliedUndoneAndSavedAsScenario()
    {
        var (workspace, window) = CreateWorkspace();
        try
        {
            window.Show();
            await WaitForIdle(workspace);

            var sample = Path.Combine(AppContext.BaseDirectory, "samples", "price-sever.xlsx");
            Assert.True(await workspace.ImportAsync(sample, new(Sheet: "Текущий прайс")));
            var grid = window.FindControl<DataGrid>("TableGrid")!;
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(5, grid.Columns.Count);
            Assert.Contains(grid.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "00017");

            window.FindControl<ComboBox>("OperationPicker")!.SelectedIndex =
                Array.IndexOf(Enum.GetValues<OperationKind>(), OperationKind.RemoveBlankRows);
            await ClickAndWait(window, workspace, "PreviewButton");
            Assert.Equal(7, workspace.VisibleTable!.Rows.Count);
            Assert.Equal(8, workspace.Active!.Table.Rows.Count);
            Assert.False(workspace.CanExport);

            await ClickAndWait(window, workspace, "ApplyButton");
            Assert.Equal(7, workspace.Active.Table.Rows.Count);
            Assert.True(await workspace.SaveScenarioAsync("Очистка", replace: false));

            await ClickAndWait(window, workspace, "UndoButton");
            Assert.Equal(8, workspace.Active.Table.Rows.Count);
            Assert.Empty(workspace.Active.Steps);

            var scenario = Assert.Single(workspace.Scenarios);
            Assert.True(await workspace.ImportAsync(sample, new(Sheet: "Архив")));
            Assert.True(await workspace.PreviewAsync(scenario.Name, scenario.Operations));
            Assert.Equal(3, workspace.VisibleTable!.Rows.Count);
            workspace.DismissPreview();
            Assert.False(workspace.HasPreview);
        }
        finally
        {
            if (workspace.CanUndo)
                await workspace.UndoAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task JoinEditorUsesSelectedColumnsAndJoinKind()
    {
        var (workspace, window) = CreateWorkspace();
        try
        {
            window.Show();
            await WaitForIdle(workspace);
            var left = new TableData(["Код", "Склад"], [["001", "Юг"], ["001", "Север"]]);
            var right = new TableData(["Склад", "Артикул", "Цена"], [["Юг", "001", 19m]]);
            var stock = new TableDocument("Остатки", "stock.csv", new(), left);
            workspace.Documents.Add(stock);
            workspace.Documents.Add(new("Цены", "prices.csv", new(), right));
            workspace.Active = stock;

            var fields = window.FindControl<StackPanel>("OperationFields")!;
            var pickers = fields.GetVisualDescendants().OfType<ComboBox>().ToArray();
            var joinKind = Assert.Single(pickers, box => AutomationProperties.GetName(box) == "Вид объединения");
            joinKind.SelectedIndex = 1;
            var rightKey = Assert.Single(pickers, box => AutomationProperties.GetName(box) == "Ключ второй таблицы");
            rightKey.SelectedItem = "Артикул";
            var addPair = Assert.Single(fields.GetVisualDescendants().OfType<Button>(),
                button => button.Content as string == "Добавить пару столбцов");
            addPair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            await ClickAndWait(window, workspace, "PreviewButton");
            Assert.True(workspace.HasPreview);
            Assert.Equal(new object?[] { "001", "Юг", 19m }, Assert.Single(workspace.VisibleTable!.Rows));

            joinKind.SelectedIndex = 0;
            Assert.False(workspace.HasPreview);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LargeTableVirtualizesRowsAndCancelsPreview()
    {
        var (workspace, window) = CreateWorkspace();
        try
        {
            window.Show();
            await WaitForIdle(workspace);
            var rows = Enumerable.Range(0, 180_000).Reverse().Select(i => new object?[] { i.ToString("D8") }).ToArray();
            var data = new TableData(["Артикул"], rows);
            var document = new TableDocument("Прайс", "price.csv", new(), data);
            workspace.Documents.Add(document);
            workspace.Active = document;

            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            var grid = window.FindControl<DataGrid>("TableGrid")!;
            Assert.InRange(grid.GetVisualDescendants().OfType<DataGridRow>().Count(), 1, 100);

            var preview = workspace.PreviewAsync("Сортировка", [new(OperationKind.Sort, ["Артикул"])]);
            Assert.True(workspace.IsBusy);
            await workspace.CancelAsync();

            Assert.False(await preview);
            Assert.False(workspace.HasPreview);
            Assert.False(workspace.IsBusy);
            Assert.Same(data, document.Table);
        }
        finally
        {
            window.Close();
        }
    }

    private (WorkspaceViewModel Workspace, MainWindow Window) CreateWorkspace()
    {
        var workspace = new WorkspaceViewModel(new WorkspaceStore(Path.Combine(_directory, "workspace.db")));
        return (workspace, new MainWindow(workspace));
    }

    private static async Task ClickAndWait(Window window, WorkspaceViewModel workspace, string name)
    {
        var button = window.FindControl<Button>(name)!;
        Assert.True(button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForIdle(workspace);
    }

    private static async Task WaitForIdle(WorkspaceViewModel workspace)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (workspace.IsBusy)
            await Task.Delay(10, timeout.Token);
        Dispatcher.UIThread.RunJobs();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }
}
