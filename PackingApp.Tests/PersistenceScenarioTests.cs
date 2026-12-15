using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PackingApp.Core;
using PackingApp.Persistence;
using Xunit;
namespace PackingApp.Tests;
public class PersistenceScenarioTests
{
    [Fact] public async Task SavedPopulationCanBeLoadedAndContinued()
    {
        await using var connection=new SqliteConnection("Data Source=:memory:");await connection.OpenAsync();
        var options=new DbContextOptionsBuilder<PackingDbContext>().UseSqlite(connection).Options;
        await using var db=new PackingDbContext(options);await db.Database.EnsureCreatedAsync();var store=new RunStore(db);
        var problem=Enumerable.Range(0,8).Select(i=>new Square(i,i%3+1)).ToList();var ga=new GeneticAlgorithm(5);var state=ga.CreateInitial(problem,new GaOptions(10,2));var best=state.Population.OrderBy(x=>x.Area).First();
        await store.SaveAsync("scenario",state,best);Assert.Contains("scenario",await store.ListAsync());
        var loaded=await store.LoadAsync("scenario");Assert.NotNull(loaded);Assert.Equal(state.Generation,loaded!.Value.State.Generation);Assert.Equal(state.Population.Count,loaded.Value.State.Population.Count);Assert.Equal(problem.Count,loaded.Value.State.Problem.Count);
        var continued=ga.Evolve(loaded.Value.State);Assert.Equal(state.Generation+2,continued.Generation);
    }
}
