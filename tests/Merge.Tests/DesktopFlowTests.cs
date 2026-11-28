using Avalonia;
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

public sealed class DesktopFlowTests
{
    [AvaloniaFact]
    public async Task GridShowsImportedValuesAndPreviewCanBeAppliedAndUndone()
    {
        var directory = Directory.CreateTempSubdirectory("merge-ui-").FullName;
        var viewModel = new WorkspaceViewModel(new WorkspaceStore(Path.Combine(directory, "workspace.db")));
        var window = new MainWindow(viewModel);
        try
        {
            window.Show();
            await WaitForIdle(viewModel);
            var sample = Path.Combine(AppContext.BaseDirectory, "samples", "price-sever.xlsx");
            Assert.True(await viewModel.ImportAsync(sample, new(Sheet: "Текущий прайс")));
            var grid = window.FindControl<DataGrid>("TableGrid")!;
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(5, grid.Columns.Count);
            Assert.Equal(8, viewModel.Active!.Table.Rows.Count);
            Assert.Contains(grid.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "00017");

            window.FindControl<ComboBox>("OperationPicker")!.SelectedIndex =
                Array.IndexOf(Enum.GetValues<OperationKind>(), OperationKind.RemoveBlankRows);
            Click(window, "PreviewButton");
            await WaitForIdle(viewModel);
            Assert.True(viewModel.HasPreview);
            Assert.Equal(7, viewModel.VisibleTable!.Rows.Count);
            Assert.Equal(8, viewModel.Active.Table.Rows.Count);
            Assert.False(viewModel.CanExport);

            Click(window, "ApplyButton");
            await WaitForIdle(viewModel);
            Assert.Equal(7, viewModel.Active.Table.Rows.Count);
            Assert.True(viewModel.CanUndo);
            Assert.True(await viewModel.SaveScenarioAsync("Очистка", replace: false));
            Click(window, "UndoButton");
            await WaitForIdle(viewModel);
            Assert.Equal(8, viewModel.Active.Table.Rows.Count);
            Assert.Empty(viewModel.Active.Steps);

            var scenario = Assert.Single(viewModel.Scenarios);
            Assert.True(await viewModel.ImportAsync(sample, new(Sheet: "Архив")));
            Assert.True(await viewModel.PreviewAsync(scenario.Name, scenario.Operations));
            Assert.Equal(3, viewModel.VisibleTable!.Rows.Count);
            viewModel.DismissPreview();
            Assert.False(viewModel.HasPreview);
        }
        finally
        {
            if (viewModel.Active?.HasUnexportedChanges == true)
                await viewModel.UndoAsync();
            window.Close();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task LargeTableVirtualizesRowsAndPreviewCanBeCancelled()
    {
        var directory = Directory.CreateTempSubdirectory("merge-large-ui-").FullName;
        var viewModel = new WorkspaceViewModel(new WorkspaceStore(Path.Combine(directory, "workspace.db")));
        var window = new MainWindow(viewModel);
        try
        {
            window.Show();
            await WaitForIdle(viewModel);
            var rows = Enumerable.Range(0, 180_000).Select(i => new object?[] { i.ToString("D8") }).Reverse().ToArray();
            var data = new TableData(["Артикул"], rows);
            var document = new TableDocument("Прайс", "price.csv", new(), data);
            viewModel.Documents.Add(document);
            viewModel.Active = document;

            var grid = window.FindControl<DataGrid>("TableGrid")!;
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.InRange(grid.GetVisualDescendants().OfType<DataGridRow>().Count(), 1, 100);

            var preview = viewModel.PreviewAsync("Сортировка", [new(OperationKind.Sort, ["Артикул"])]);
            Assert.True(viewModel.IsBusy);
            await viewModel.Cancel();

            Assert.False(await preview);
            Assert.False(viewModel.HasPreview);
            Assert.False(viewModel.IsBusy);
            Assert.Same(data, viewModel.Active.Table);
        }
        finally
        {
            window.Close();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Click(Window window, string name)
    {
        var button = window.FindControl<Button>(name)!;
        Assert.True(button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task WaitForIdle(WorkspaceViewModel viewModel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (viewModel.IsBusy)
            await Task.Delay(10, timeout.Token);
        Dispatcher.UIThread.RunJobs();
    }
}
