using PackingApp.Core;
using Xunit;

namespace PackingApp.Tests;

public class GeneticAlgorithmTests
{
    private static List<Square> CreateProblem(int count) =>
        Enumerable.Range(0, count).Select(i => new Square(i, i % 3 + 1)).ToList();

    [Fact]
    public void InitialPopulationContainsOnlyNonOverlappingLayouts()
    {
        var problem = CreateProblem(20);
        var state = new GeneticAlgorithm(42).CreateInitial(problem, new GaOptions(20, 5));

        Assert.Equal(20, state.Population.Count);
        Assert.All(state.Population, p => Assert.True(PackingMetrics.IsValid(p)));
        Assert.All(state.Population, p => Assert.Equal(problem.Count, p.Order.Count));
    }

    [Fact]
    public void EvolutionKeepsSquaresAndProducesValidLayout()
    {
        var problem = CreateProblem(36);
        var ga = new GeneticAlgorithm(7);
        var state = ga.CreateInitial(problem, new GaOptions(24, 4));
        var result = ga.Evolve(state);

        Assert.Equal(4, result.Generation);
        Assert.Equal(5, result.FitnessHistory.Count);
        Assert.Equal(5, result.BestGenerationHistory.Count);
        Assert.Equal(5, result.BestEverHistory.Count);

        Assert.All(result.FitnessHistory,
            value => Assert.True(double.IsFinite(value) && value > 0));

        Assert.All(
            result.BestEverHistory.Zip(result.BestEverHistory.Skip(1)),
            pair => Assert.True(pair.First >= pair.Second));

        Assert.Equal(problem.Count, result.Best.Squares.Count);
        Assert.True(PackingMetrics.IsValid(result.Best));
        Assert.True(result.Best.Area > 0);

        Assert.Equal(
            problem.Select(s => s.Id).Order(),
            result.Best.Squares.Select(s => s.Id).Order());
    }

    [Fact]
    public void DecoderAlwaysProducesNonNegativeCoordinatesAndNoOverlaps()
    {
        var problem = CreateProblem(45);
        var state = new GeneticAlgorithm(123).CreateInitial(problem, new GaOptions(32, 3));

        foreach (var individual in state.Population)
        {
            Assert.True(PackingMetrics.IsValid(individual));
            Assert.All(individual.Squares, s => Assert.True(s.X >= 0 && s.Y >= 0));
            Assert.Equal(individual.Width * individual.Height, individual.Area);
        }
    }

    [Fact]
    public void MigrationInjectsOnlyCompatibleValidIndividuals()
    {
        var problem = CreateProblem(12);
        var ga = new GeneticAlgorithm(9);
        var state = ga.CreateInitial(problem, new GaOptions(12, 2));
        var migrant = state.Population[0].Clone();
        var migrated = ga.InjectMigrants(state, new[] { migrant });

        Assert.Equal(state.Population.Count, migrated.Population.Count);
        Assert.All(migrated.Population, p => Assert.True(PackingMetrics.IsValid(p)));
    }

    [Fact]
    public void MigrationRejectsIndividualsFromAnotherProblem()
    {
        var problem = CreateProblem(10);
        var ga = new GeneticAlgorithm(9);
        var state = ga.CreateInitial(problem, new GaOptions(12, 2));
        var otherProblem = CreateProblem(9);
        var foreign = new GeneticAlgorithm(10).CreateInitial(otherProblem, new GaOptions(8, 2)).Population[0];

        var migrated = ga.InjectMigrants(state, new[] { foreign });

        Assert.Equal(state.Population.Count, migrated.Population.Count);
        Assert.All(migrated.Population, p => Assert.Equal(problem.Count, p.Squares.Count));
    }
}
