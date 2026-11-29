using System.Net;
using Microsoft.Azure.Cosmos;
using TeamForMe.Shared;

/// <summary>
/// Almacén de equipos. Dos implementaciones, elegidas con <c>Persistence:Provider</c>:
/// <see cref="TeamStore"/> (memoria, 1 réplica) y <see cref="CosmosTeamRepository"/> (Cosmos DB,
/// varias réplicas). Ambas garantizan que <c>filled</c> nunca supera <c>capacity</c>.
/// </summary>
public interface ITeamRepository
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<IReadOnlyList<TeamState>> ByEventAsync(string eventId, CancellationToken ct = default);
    Task<TeamState?> FindAsync(string id, CancellationToken ct = default);
    Task<ReserveResult> ReserveAsync(string id, CancellationToken ct = default);
    Task<bool> ReleaseAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<TeamState>> SnapshotAsync(CancellationToken ct = default);
    Task RestoreAsync(IReadOnlyList<TeamState> teams, CancellationToken ct = default);
}

/// <summary>
/// Equipos en el contenedor <c>teams</c> (clave de partición <c>/id</c>: reservar y liberar solo
/// conocen el id del equipo, así que son operaciones puntuales sobre una partición).
/// </summary>
public sealed class CosmosTeamRepository(Database database) : ITeamRepository
{
    private readonly Container _teams = database.GetContainer("teams");

    // Escritura condicional atómica en el servidor: no hace falta lock ni reintentos con ETag.
    private static readonly PatchItemRequestOptions HasFreeSeat = new() { FilterPredicate = "FROM c WHERE c.filled < c.capacity" };
    private static readonly PatchItemRequestOptions HasTakenSeat = new() { FilterPredicate = "FROM c WHERE c.filled > 0" };

    /// <summary>Semilla idempotente: solo si el contenedor está vacío; un 409 (otra réplica ya la insertó) se ignora.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var count = await _teams.QueryAllAsync<int>(new QueryDefinition("SELECT VALUE COUNT(1) FROM c"), ct);
        if (count.FirstOrDefault() > 0)
        {
            foreach (var team in await SnapshotAsync(ct))
            {
                TeamStore.Publish(team);
            }
            return;
        }
        foreach (var team in TeamStore.Seed())
        {
            try
            {
                await _teams.CreateItemAsync(team, new PartitionKey(team.Id), cancellationToken: ct);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
            }
            TeamStore.Publish(team);
        }
    }

    public async Task<IReadOnlyList<TeamState>> ByEventAsync(string eventId, CancellationToken ct = default) =>
        await _teams.QueryAllAsync<TeamState>(
            new QueryDefinition("SELECT * FROM c WHERE c.eventId = @eventId").WithParameter("@eventId", eventId), ct);

    public Task<TeamState?> FindAsync(string id, CancellationToken ct = default) =>
        _teams.TryReadAsync<TeamState>(id, new PartitionKey(id), ct);

    public async Task<ReserveResult> ReserveAsync(string id, CancellationToken ct = default)
    {
        try
        {
            var response = await _teams.PatchItemAsync<TeamState>(
                id, new PartitionKey(id), [PatchOperation.Increment("/filled", 1)], HasFreeSeat, ct);
            var team = response.Resource;
            TeamStore.Publish(team);
            return new ReserveResult.Reserved(new SeatReservation(team.Id, team.Filled, team.Capacity, team.AlwaysRejects));
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return new ReserveResult.Full();
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new ReserveResult.NotFound();
        }
    }

    public async Task<bool> ReleaseAsync(string id, CancellationToken ct = default)
    {
        try
        {
            var response = await _teams.PatchItemAsync<TeamState>(
                id, new PartitionKey(id), [PatchOperation.Increment("/filled", -1)], HasTakenSeat, ct);
            TeamStore.Publish(response.Resource);
            return true;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return true; // ya estaba en 0: mismo resultado que en memoria (Math.Max(0, …))
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<TeamState>> SnapshotAsync(CancellationToken ct = default) =>
        await _teams.QueryAllAsync<TeamState>(new QueryDefinition("SELECT * FROM c"), ct);

    public async Task RestoreAsync(IReadOnlyList<TeamState> teams, CancellationToken ct = default)
    {
        await _teams.ReplaceAllAsync(teams, t => t.Id, t => t.Id, "id", ct);
        foreach (var team in teams)
        {
            TeamStore.Publish(team);
        }
    }
}
