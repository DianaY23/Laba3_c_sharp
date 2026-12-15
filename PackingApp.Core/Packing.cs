using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PackingApp.Core;

/// <summary>Один квадрат исходной задачи.</summary>
public sealed record Square(int Id, int Side);

/// <summary>Размещение квадрата на целочисленной плоскости.</summary>
public sealed record PlacedSquare(int Id, int Side, int X, int Y);

/// <summary>Особь: перестановка квадратов и полученное декодером размещение.</summary>
public sealed class PackingIndividual
{
    public List<int> Order { get; set; } = new();
    public List<PlacedSquare> Squares { get; set; } = new();
    public int Area { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fitness => Area;

    public PackingIndividual Clone() => new()
    {
        Order = Order.ToList(),
        Squares = Squares.Select(s => s with { }).ToList(),
        Area = Area,
        Width = Width,
        Height = Height
    };
}

public sealed record GaOptions(
    int PopulationSize = 100,
    int GenerationsPerStep = 20,
    double MutationRate = 0.25,
    int MigrationCount = 2,
    int Seed = 0);

public sealed record IslandState(List<Square> Problem, List<PackingIndividual> Population, int Generation, GaOptions Options);
public sealed record StepResult(
    IslandState State,
    PackingIndividual Best,
    int Generation,
    List<double> FitnessHistory,
    List<double> BestGenerationHistory,
    List<double> BestEverHistory);

public static class PackingMetrics
{
    public static bool Overlap(PlacedSquare a, PlacedSquare b) =>
        a.X < b.X + b.Side && b.X < a.X + a.Side &&
        a.Y < b.Y + b.Side && b.Y < a.Y + a.Side;

    public static bool IsValid(PackingIndividual individual)
    {
        if (individual.Squares.Any(s => s.Side <= 0 || s.X < 0 || s.Y < 0))
            return false;

        for (int i = 0; i < individual.Squares.Count; i++)
        for (int j = i + 1; j < individual.Squares.Count; j++)
            if (Overlap(individual.Squares[i], individual.Squares[j]))
                return false;

        return true;
    }

    public static void Recalculate(PackingIndividual individual)
    {
        if (individual.Squares.Count == 0)
        {
            individual.Width = individual.Height = individual.Area = 0;
            return;
        }

        individual.Width = individual.Squares.Max(s => s.X + s.Side);
        individual.Height = individual.Squares.Max(s => s.Y + s.Side);
        individual.Area = checked(individual.Width * individual.Height);
    }

    /// <summary>Сравнение решений: площадь, затем компактность прямоугольника.</summary>
    public static int Compare(PackingIndividual? a, PackingIndividual? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return 1;
        if (b is null) return -1;

        int c = a.Area.CompareTo(b.Area);
        if (c != 0) return c;
        c = Math.Abs(a.Width - a.Height).CompareTo(Math.Abs(b.Width - b.Height));
        if (c != 0) return c;
        c = (a.Width + a.Height).CompareTo(b.Width + b.Height);
        if (c != 0) return c;
        c = Math.Max(a.Width, a.Height).CompareTo(Math.Max(b.Width, b.Height));
        if (c != 0) return c;
        c = a.Height.CompareTo(b.Height);
        return c != 0 ? c : a.Width.CompareTo(b.Width);
    }
}

/// <summary>
/// </summary>
public sealed class GeneticAlgorithm
{
    private readonly Random _random;

    public GeneticAlgorithm(int? seed = null)
    {
        _random = seed.HasValue ? new Random(seed.Value) : new Random(Random.Shared.Next());
    }

    public IslandState CreateInitial(List<Square> problem, GaOptions options)
    {
        ValidateProblem(problem);
        ValidateOptions(options);

        var population = new List<PackingIndividual>(options.PopulationSize);
        for (int i = 0; i < options.PopulationSize; i++)
        {
            var order = CreateInitialOrder(problem, i);
            var individual = new PackingIndividual { Order = order };
            DecodeInto(individual, problem);
            population.Add(individual);
        }

        EnsurePhenotypeDiversity(population, problem);
        SortPopulation(population);
        return new IslandState(problem.Select(s => s with { }).ToList(), population, 0, options);
    }

    public StepResult Evolve(IslandState state, CancellationToken token = default)
    {
        ValidateProblem(state.Problem);
        ValidateOptions(state.Options);
        if (state.Population.Count < 4)
            throw new ArgumentException("В популяции должно быть не менее четырёх особей.");

        var population = state.Population.Select(NormalizeAndClone).ToList();
        EvaluatePopulation(population, state.Problem, token);
        SortPopulation(population);
        var bestEver = population[0].Clone();
        var fitnessHistory = new List<double> { population.Average(x => (double)x.Area) };
        var bestGenerationHistory = new List<double> { population[0].Area };
        var bestEverHistory = new List<double> { bestEver.Area };

        int generations = Math.Max(1, state.Options.GenerationsPerStep);
        for (int generation = 0; generation < generations; generation++)
        {
            token.ThrowIfCancellationRequested();
            SortPopulation(population);

            int eliteCount = Math.Clamp(population.Count / 10, 2, Math.Max(2, population.Count / 3));
            var next = population.Take(eliteCount).Select(p => p.Clone()).ToList();
            var phenotypeKeys = new HashSet<string>(next.Select(PhenotypeKey));

            int attempts = 0;
            int maxAttempts = population.Count * 12;
            while (next.Count < population.Count && attempts++ < maxAttempts)
            {
                token.ThrowIfCancellationRequested();
                PackingIndividual child;

                if (_random.NextDouble() < 0.16)
                {
                    child = new PackingIndividual { Order = RandomOrder(state.Problem) };
                }
                else
                {
                    var parentA = Tournament(population);
                    var parentB = Tournament(population);
                    child = new PackingIndividual
                    {
                        Order = OrderCrossover(parentA.Order, parentB.Order)
                    };

                    double mutationProbability = Math.Max(0.55, state.Options.MutationRate);
                    if (_random.NextDouble() < mutationProbability)
                    {
                        int mutationCount = _random.Next(1, 4);
                        for (int m = 0; m < mutationCount; m++)
                            Mutate(child.Order);
                    }
                }

                DecodeInto(child, state.Problem);
                string key = PhenotypeKey(child);
                if (phenotypeKeys.Add(key))
                    next.Add(child);
            }

            while (next.Count < population.Count)
            {
                token.ThrowIfCancellationRequested();
                var immigrant = new PackingIndividual { Order = RandomOrder(state.Problem) };
                DecodeInto(immigrant, state.Problem);
                next.Add(immigrant);
            }

            population = next;
            SortPopulation(population);

            int localCount = Math.Min(4, population.Count);
            for (int i = 0; i < localCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var improved = TryImproveAnnealing(population[i], state.Problem, token);
                if (PackingMetrics.Compare(improved, population[i]) < 0)
                    population[i] = improved;
            }

            EnsurePhenotypeDiversity(population, state.Problem);
            SortPopulation(population);

            var bestGeneration = population[0].Clone();

            if (PackingMetrics.Compare(bestGeneration, bestEver) < 0)
                bestEver = bestGeneration.Clone();

            if (PackingMetrics.Compare(bestEver, population[^1]) < 0)
                population[^1] = bestEver.Clone();

            SortPopulation(population);

            fitnessHistory.Add(population.Average(x => (double)x.Area));
            bestGenerationHistory.Add(bestGeneration.Area);
            bestEverHistory.Add(bestEver.Area);
        }

        SortPopulation(population);
        var nextState = state with
        {
            Population = population,
            Generation = state.Generation + generations
        };
        return new StepResult(
            nextState,
            population[0].Clone(),
            nextState.Generation,
            fitnessHistory,
            bestGenerationHistory,
            bestEverHistory);
    }

    public IslandState InjectMigrants(IslandState state, IEnumerable<PackingIndividual> migrants)
    {
        var population = state.Population.Select(NormalizeAndClone).ToList();
        EvaluatePopulation(population, state.Problem, CancellationToken.None);
        SortPopulation(population);
        var keys = new HashSet<string>(population.Select(PhenotypeKey));

        foreach (var migrant in migrants)
        {
            if (!HasSameSquares(migrant, state.Problem))
                continue;

            var candidate = NormalizeAndClone(migrant);
            DecodeInto(candidate, state.Problem);
            if (!PackingMetrics.IsValid(candidate))
                continue;

            string key = PhenotypeKey(candidate);
            if (!keys.Add(key))
                continue;

            SortPopulation(population);
            if (PackingMetrics.Compare(candidate, population[^1]) < 0)
            {
                keys.Remove(PhenotypeKey(population[^1]));
                population[^1] = candidate;
            }
        }

        SortPopulation(population);
        return state with { Population = population };
    }

    private List<int> CreateInitialOrder(List<Square> problem, int index)
    {
        if (index % 4 == 0)
            return problem.OrderByDescending(s => s.Side).ThenBy(_ => _random.Next()).Select(s => s.Id).ToList();
        if (index % 4 == 1)
            return problem.OrderBy(s => s.Side).ThenBy(_ => _random.Next()).Select(s => s.Id).ToList();
        if (index % 4 == 2)
        {
            var groups = problem.GroupBy(s => s.Side)
                .OrderByDescending(g => g.Key)
                .Select(g => g.OrderBy(_ => _random.Next()).Select(s => s.Id).ToList())
                .ToList();
            var result = new List<int>(problem.Count);
            while (groups.Any(g => g.Count > 0))
                foreach (var group in groups)
                    if (group.Count > 0)
                    {
                        result.Add(group[0]);
                        group.RemoveAt(0);
                    }
            return result;
        }
        return RandomOrder(problem);
    }

    private List<int> RandomOrder(List<Square> problem) =>
        problem.Select(s => s.Id).OrderBy(_ => _random.Next()).ToList();

    private static void ValidateProblem(IReadOnlyCollection<Square> problem)
    {
        if (problem.Count == 0)
            throw new ArgumentException("Задача должна содержать хотя бы один квадрат.");
        if (problem.Any(s => s.Side is < 1 or > 3))
            throw new ArgumentException("Допустимы только квадраты со сторонами 1, 2 и 3.");
        if (problem.Select(s => s.Id).Distinct().Count() != problem.Count)
            throw new ArgumentException("Идентификаторы квадратов должны быть уникальными.");
    }

    private static void ValidateOptions(GaOptions options)
    {
        if (options.PopulationSize < 4)
            throw new ArgumentException("Размер популяции должен быть не меньше 4.");
        if (options.GenerationsPerStep < 1)
            throw new ArgumentException("Число поколений за шаг должно быть положительным.");
        if (options.MutationRate is < 0 or > 1)
            throw new ArgumentException("Вероятность мутации должна находиться в диапазоне от 0 до 1.");
    }

    private static bool HasSameSquares(PackingIndividual individual, IReadOnlyCollection<Square> problem)
    {
        if (individual.Squares.Count != problem.Count)
            return false;
        var expected = problem.ToDictionary(s => s.Id, s => s.Side);
        return individual.Squares.All(s => expected.TryGetValue(s.Id, out int side) && side == s.Side)
               && individual.Squares.Select(s => s.Id).Distinct().Count() == problem.Count;
    }

    private static PackingIndividual NormalizeAndClone(PackingIndividual source)
    {
        var clone = source.Clone();
        if (clone.Order.Count == 0 && clone.Squares.Count > 0)
            clone.Order = clone.Squares.OrderBy(s => s.Y).ThenBy(s => s.X).Select(s => s.Id).ToList();
        return clone;
    }

    private void EvaluatePopulation(List<PackingIndividual> population, List<Square> problem, CancellationToken token)
    {
        Parallel.ForEach(population,
            new ParallelOptions { CancellationToken = token },
            individual => DecodeInto(individual, problem));
    }

    private static void SortPopulation(List<PackingIndividual> population) =>
        population.Sort(PackingMetrics.Compare);

    private PackingIndividual Tournament(List<PackingIndividual> population)
    {
        var best = population[_random.Next(population.Count)];
        for (int i = 1; i < 4; i++)
        {
            var candidate = population[_random.Next(population.Count)];
            if (PackingMetrics.Compare(candidate, best) < 0)
                best = candidate;
        }
        return best;
    }

    private List<int> OrderCrossover(IReadOnlyList<int> first, IReadOnlyList<int> second)
    {
        int count = first.Count;
        if (count < 2) return first.ToList();

        int left = _random.Next(count);
        int right = _random.Next(left + 1, count + 1);
        var child = Enumerable.Repeat(int.MinValue, count).ToArray();
        var used = new HashSet<int>();
        for (int i = left; i < right; i++)
        {
            child[i] = first[i];
            used.Add(first[i]);
        }

        int write = right % count;
        for (int offset = 0; offset < count; offset++)
        {
            int gene = second[(right + offset) % count];
            if (used.Contains(gene)) continue;
            while (child[write] != int.MinValue)
                write = (write + 1) % count;
            child[write] = gene;
            used.Add(gene);
        }
        return child.ToList();
    }

    private void Mutate(List<int> order)
    {
        if (order.Count < 2) return;
        int a = _random.Next(order.Count);
        int b = _random.Next(order.Count - 1);
        if (b >= a) b++;

        switch (_random.Next(4))
        {
            case 0:
            case 1:
                (order[a], order[b]) = (order[b], order[a]);
                break;
            case 2:
                int value = order[a];
                order.RemoveAt(a);
                order.Insert(b, value);
                break;
            default:
                int from = Math.Min(a, b);
                int to = Math.Max(a, b);
                order.Reverse(from, to - from + 1);
                break;
        }
    }

    private PackingIndividual TryImproveAnnealing(PackingIndividual source, List<Square> problem, CancellationToken token)
    {
        var current = source.Clone();
        var best = source.Clone();
        int attempts = Math.Clamp(source.Order.Count * 3, 48, 160);

        for (int i = 0; i < attempts; i++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = current.Clone();
            int mutationCount = _random.Next(1, 4);
            for (int m = 0; m < mutationCount; m++)
                Mutate(candidate.Order);
            DecodeInto(candidate, problem);

            if (PackingMetrics.Compare(candidate, best) < 0)
                best = candidate.Clone();

            int delta = candidate.Area - current.Area;
            double temperature = Math.Max(0.75, source.Area * 0.018) * (1.0 - (double)i / attempts);
            bool accept = delta <= 0 || _random.NextDouble() < Math.Exp(-delta / temperature);
            if (accept)
                current = candidate;
        }
        return best;
    }

    private static string PhenotypeKey(PackingIndividual individual) =>
        string.Join(";", individual.Squares
            .OrderBy(s => s.Side)
            .ThenBy(s => s.Y)
            .ThenBy(s => s.X)
            .Select(s => $"{s.Side}:{s.X}:{s.Y}"));

    private void EnsurePhenotypeDiversity(List<PackingIndividual> population, List<Square> problem)
    {
        var seen = new HashSet<string>();
        for (int i = 0; i < population.Count; i++)
        {
            string key = PhenotypeKey(population[i]);
            if (seen.Add(key)) continue;

            bool replaced = false;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                var candidate = new PackingIndividual { Order = RandomOrder(problem) };
                DecodeInto(candidate, problem);
                string candidateKey = PhenotypeKey(candidate);
                if (!seen.Add(candidateKey)) continue;
                population[i] = candidate;
                replaced = true;
                break;
            }
            if (!replaced)
                seen.Add(key);
        }
    }

    /// <summary>
    /// </summary>
    private static void DecodeInto(PackingIndividual individual, List<Square> problem)
    {
        var byId = problem.ToDictionary(s => s.Id);
        var order = individual.Order.Where(byId.ContainsKey).Distinct().ToList();
        var seen = order.ToHashSet();
        order.AddRange(problem.Where(s => !seen.Contains(s.Id)).Select(s => s.Id));

        var placed = new List<PlacedSquare>(problem.Count);
        foreach (int id in order)
        {
            var square = byId[id];
            var xs = new SortedSet<int> { 0 };
            var ys = new SortedSet<int> { 0 };
            foreach (var p in placed)
            {
                xs.Add(p.X + p.Side);
                ys.Add(p.Y + p.Side);
            }

            int currentWidth = placed.Count == 0 ? 0 : placed.Max(p => p.X + p.Side);
            int currentHeight = placed.Count == 0 ? 0 : placed.Max(p => p.Y + p.Side);
            PlacedSquare? bestPosition = null;
            (long Area, int Imbalance, int Perimeter, int NegativeContact, int Y, int X) bestScore =
                (long.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);

            foreach (int y in ys)
            foreach (int x in xs)
            {
                var candidate = new PlacedSquare(square.Id, square.Side, x, y);
                if (placed.Any(p => PackingMetrics.Overlap(candidate, p)))
                    continue;

                int width = Math.Max(currentWidth, x + square.Side);
                int height = Math.Max(currentHeight, y + square.Side);
                long area = (long)width * height;
                int imbalance = Math.Abs(width - height);
                int perimeter = 2 * (width + height);
                int contact = CalculateContact(candidate, placed);
                var score = (area, imbalance, perimeter, -contact, y, x);
                if (score.CompareTo(bestScore) < 0)
                {
                    bestScore = score;
                    bestPosition = candidate;
                }
            }

            bestPosition ??= new PlacedSquare(square.Id, square.Side, currentWidth, 0);
            placed.Add(bestPosition);
        }

        individual.Order = order;
        individual.Squares = placed;
        PackingMetrics.Recalculate(individual);
    }

    private static int CalculateContact(PlacedSquare candidate, List<PlacedSquare> placed)
    {
        int contact = 0;
        if (candidate.X == 0) contact += candidate.Side;
        if (candidate.Y == 0) contact += candidate.Side;

        foreach (var other in placed)
        {
            if (candidate.X + candidate.Side == other.X || other.X + other.Side == candidate.X)
            {
                int overlapY = Math.Max(0, Math.Min(candidate.Y + candidate.Side, other.Y + other.Side)
                                            - Math.Max(candidate.Y, other.Y));
                contact += overlapY;
            }
            if (candidate.Y + candidate.Side == other.Y || other.Y + other.Side == candidate.Y)
            {
                int overlapX = Math.Max(0, Math.Min(candidate.X + candidate.Side, other.X + other.Side)
                                            - Math.Max(candidate.X, other.X));
                contact += overlapX;
            }
        }
        return contact;
    }
}
