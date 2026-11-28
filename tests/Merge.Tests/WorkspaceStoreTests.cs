using Merge.Core;
using Microsoft.Data.Sqlite;

namespace Merge.Tests;

public sealed class WorkspaceStoreTests
{
    [Fact]
    public void ScenariosAndHistorySurviveReopening()
    {
        var directory = Directory.CreateTempSubdirectory("merge-store-").FullName;
        try
        {
            var path = Path.Combine(directory, "workspace.db");
            var store = new WorkspaceStore(path);
            store.Initialize();
            store.SaveScenario(new("Прайсы",
                [new(OperationKind.Append, Source: "Поставщик Б"), new(OperationKind.MinimumPrice, ["Код", "Цена"])]));
            store.AddHistory(new(DateTimeOffset.Now, "Импорт", "Прайс", 3, "Успешно"));

            var reopened = new WorkspaceStore(path);
            reopened.Initialize();
            var scenario = Assert.Single(reopened.LoadScenarios());
            Assert.Equal("Поставщик Б", scenario.Operations[0].Source);
            Assert.Equal(["Код", "Цена"], Assert.IsType<string[]>(scenario.Operations[1].Columns));
            Assert.Equal(3, Assert.Single(reopened.LoadHistory()).Rows);
            reopened.DeleteScenario(scenario.Name);
            Assert.Empty(reopened.LoadScenarios());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}
