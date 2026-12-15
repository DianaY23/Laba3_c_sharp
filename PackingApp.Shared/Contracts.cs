using PackingApp.Core;

namespace PackingApp.Shared;

public sealed record CreateIslandRequest(
    List<Square> Problem,
    GaOptions Options,
    int? Seed = null);

public sealed record StepIslandRequest(IslandState State);

public sealed record MigrateRequest(
    IslandState State,
    List<PackingIndividual> Migrants);

public sealed record IslandResponse(
    IslandState State,
    PackingIndividual Best,
    int Generation,
    string ServiceId,
    List<double>? FitnessHistory = null,
    List<double>? BestGenerationHistory = null,
    List<double>? BestEverHistory = null);

public sealed record SaveRunRequest(
    string Name,
    IslandState State,
    PackingIndividual Best);
