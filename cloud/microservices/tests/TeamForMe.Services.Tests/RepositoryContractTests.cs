using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Azure.Identity;
using System.Text.Json;
using Xunit;

namespace TeamForMe.Services.Tests;

/// <summary>
/// Contrato de los repositorios (fase 2): las mismas pruebas para la implementación en memoria
/// (siempre) y para Cosmos DB (solo con la variable COSMOS_TEST_ENDPOINT, contra una base
/// "teamforme-tests" aparte; autenticación con DefaultAzureCredential: az login o identidad).
/// </summary>
public abstract class TeamRepositoryContract
{
    protected abstract Task<ITeamRepository> CreateAsync(params TeamState[] teams);

    private static TeamState Team(string id, int capacity, int filled) =>
        new() { Id = id, EventId = "evt-test", Name = id, Tag = "test", Capacity = capacity, Filled = filled };

    protected async Task Diez_reservas_al_ultimo_cupo()
    {
        var repo = await CreateAsync(Team("t-last", capacity: 5, filled: 4));

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => repo.ReserveAsync("t-last")));

        Assert.Single(results.OfType<ReserveResult.Reserved>());
        Assert.Equal(9, results.OfType<ReserveResult.Full>().Count());
        Assert.Equal(5, (await repo.FindAsync("t-last"))!.Filled);
    }

    protected async Task Liberar_y_NotFound()
    {
        var repo = await CreateAsync(Team("t-empty", capacity: 3, filled: 0));

        Assert.True(await repo.ReleaseAsync("t-empty"));
        Assert.Equal(0, (await repo.FindAsync("t-empty"))!.Filled);
        Assert.False(await repo.ReleaseAsync("no-existe"));
        Assert.IsType<ReserveResult.NotFound>(await repo.ReserveAsync("no-existe"));
    }

    protected async Task ByEvent_y_Restore()
    {
        var repo = await CreateAsync(Team("t-a", 2, 1), Team("t-b", 2, 0));

        await repo.RestoreAsync([Team("t-c", 4, 2)]);

        var teams = await repo.ByEventAsync("evt-test");
        Assert.Equal("t-c", Assert.Single(teams).Id);
        Assert.Null(await repo.FindAsync("t-a"));
    }
}

public sealed class MemoryTeamRepositoryTests : TeamRepositoryContract
{
    protected override Task<ITeamRepository> CreateAsync(params TeamState[] teams)
    {
        var store = new TeamStore();
        store.Restore(teams);
        return Task.FromResult<ITeamRepository>(store);
    }

    [Fact] public Task Diez_reservas_simultaneas_al_ultimo_cupo_solo_aceptan_una() => Diez_reservas_al_ultimo_cupo();
    [Fact] public Task Liberar_nunca_baja_de_cero_y_equipo_inexistente_es_NotFound() => Liberar_y_NotFound();
    [Fact] public Task ByEvent_y_Restore_reemplazan_el_estado() => ByEvent_y_Restore();
}

[Collection("cosmos")]
public sealed class CosmosTeamRepositoryTests : TeamRepositoryContract
{
    protected override async Task<ITeamRepository> CreateAsync(params TeamState[] teams)
    {
        var repo = new CosmosTeamRepository(await CosmosTestDatabase.GetAsync());
        await repo.RestoreAsync(teams);
        return repo;
    }

    [CosmosFact] public Task Diez_reservas_simultaneas_al_ultimo_cupo_solo_aceptan_una() => Diez_reservas_al_ultimo_cupo();
    [CosmosFact] public Task Liberar_nunca_baja_de_cero_y_equipo_inexistente_es_NotFound() => Liberar_y_NotFound();
    [CosmosFact] public Task ByEvent_y_Restore_reemplazan_el_estado() => ByEvent_y_Restore();
}

public sealed class NotificationIdempotencyTests
{
    [Fact]
    public void El_mismo_evento_no_duplica_la_notificacion()
    {
        var store = new NotificationStore();
        var evt = new ApplicationResolvedEvent("u-1", "app-1", "t1", "accepted");

        var first = store.Add(evt);
        var retry = store.Add(evt);

        Assert.Equal(first.Id, retry.Id);
        Assert.Single(store.ForUser("u-1"));
        Assert.Equal("ntf-app-1-accepted", first.Id);
    }
}

public sealed class ApplicationRepositoryTests
{
    [Fact]
    public async Task Resolver_dos_veces_la_misma_postulacion_solo_gana_una_vez()
    {
        IApplicationRepository repo = new ApplicationStore(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Applications:ResolveDelaySeconds"] = "0" })
            .Build());
        await repo.AddAsync(new CreateApplicationInput("t1", "Ana", "ana@example.com", "QA", "Probar"), "u-1", alwaysRejects: false);
        var entry = Assert.Single(await repo.DuePendingAsync(DateTimeOffset.UtcNow.AddSeconds(1)));

        Assert.True(await repo.TryResolveAsync(entry, "accepted"));
        Assert.False(await repo.TryResolveAsync(entry, "accepted"));
        Assert.Equal(0, await repo.CountPendingAsync());
    }
}

/// <summary>Se ejecuta solo si COSMOS_TEST_ENDPOINT está definido.</summary>
public sealed class CosmosFactAttribute : FactAttribute
{
    public CosmosFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COSMOS_TEST_ENDPOINT")))
        {
            Skip = "Sin COSMOS_TEST_ENDPOINT: pruebas contra Cosmos DB omitidas.";
        }
    }
}

/// <summary>
/// Base "teamforme-tests" con el contenedor "teams" (partición /id) en la cuenta de COSMOS_TEST_ENDPOINT.
/// Se crea una vez a mano (el rol de datos no puede crear bases):
/// az cosmosdb sql database create -a &lt;cuenta&gt; -g rg-teamforme -n teamforme-tests --throughput 400
/// az cosmosdb sql container create -a &lt;cuenta&gt; -g rg-teamforme -d teamforme-tests -n teams -p /id
/// </summary>
internal static class CosmosTestDatabase
{
    private static Database? _database;

    public static async Task<Database> GetAsync()
    {
        if (_database is not null)
        {
            return _database;
        }
        var client = new CosmosClient(Environment.GetEnvironmentVariable("COSMOS_TEST_ENDPOINT"), new DefaultAzureCredential(),
            new CosmosClientOptions { UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) });
        _database = client.GetDatabase("teamforme-tests");
        return _database;
    }
}
