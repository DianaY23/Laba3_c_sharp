using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using PackingApp.Core;
using PackingApp.Shared;
using Xunit;
namespace PackingApp.Tests;
public class ComputeServiceScenarioTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;
    public ComputeServiceScenarioTests(WebApplicationFactory<Program> factory)=>_client=factory.CreateClient();
    [Fact] public async Task PingEndpointReturnsOk()
    {
        var response=await _client.GetAsync("/api/packing/ping");Assert.Equal(HttpStatusCode.OK,response.StatusCode);
    }
    [Fact] public async Task IslandCanBeCreatedEvolvedAndReceiveMigrants()
    {
        var problem=Enumerable.Range(0,9).Select(i=>new Square(i,i%3+1)).ToList();
        var create=await _client.PostAsJsonAsync("/api/island/create",new CreateIslandRequest(problem,new GaOptions(12,3),123));create.EnsureSuccessStatusCode();
        var island=(await create.Content.ReadFromJsonAsync<IslandResponse>())!;Assert.Equal(12,island.State.Population.Count);
        var step=await _client.PostAsJsonAsync("/api/island/step",new StepIslandRequest(island.State));step.EnsureSuccessStatusCode();
        var evolved=(await step.Content.ReadFromJsonAsync<IslandResponse>())!;Assert.Equal(3,evolved.Generation);Assert.True(PackingMetrics.IsValid(evolved.Best));
        var migration=await _client.PostAsJsonAsync("/api/island/migrate",new MigrateRequest(evolved.State,new(){evolved.Best}));migration.EnsureSuccessStatusCode();
    }
    [Fact] public async Task InvalidProblemReturnsBadRequest()
    {
        var response=await _client.PostAsJsonAsync("/api/island/create",new CreateIslandRequest(new(){new Square(1,5)},new GaOptions()));Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
    }
}
