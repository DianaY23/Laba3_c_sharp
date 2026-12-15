using PackingApp.Core;
using PackingApp.Shared;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var serviceId = $"{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..6]}";

app.MapGet("/api/packing/ping", () =>
    Results.Ok(new { status = "ok", serviceId }));

app.MapPost("/api/island/create", (CreateIslandRequest req) =>
{
    try
    {
        var ga = new GeneticAlgorithm(req.Seed);
        var state = ga.CreateInitial(req.Problem, req.Options);
        var best = state.Population
            .OrderBy(x => x, Comparer<PackingIndividual>.Create(PackingMetrics.Compare))
            .First();

        return Results.Ok(new IslandResponse(state, best, 0, serviceId));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/island/step", (StepIslandRequest req, CancellationToken ct) =>
{
    try
    {
        var result = new GeneticAlgorithm().Evolve(req.State, ct);

        return Results.Ok(new IslandResponse(
            result.State,
            result.Best,
            result.Generation,
            serviceId,
            result.FitnessHistory,
            result.BestGenerationHistory,
            result.BestEverHistory));
    }
    catch (OperationCanceledException)
    {
        return Results.StatusCode(499);
    }
});

app.MapPost("/api/island/migrate", (MigrateRequest req) =>
{
    var state = new GeneticAlgorithm().InjectMigrants(req.State, req.Migrants);
    var best = state.Population
        .OrderBy(x => x, Comparer<PackingIndividual>.Create(PackingMetrics.Compare))
        .First();

    return Results.Ok(new IslandResponse(state, best, state.Generation, serviceId));
});

app.Run();

public partial class Program { }
