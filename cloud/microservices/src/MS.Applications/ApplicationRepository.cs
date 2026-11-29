using System.Net;
using Microsoft.Azure.Cosmos;
using TeamForMe.Shared;

/// <summary>
/// Almacén de postulaciones. <see cref="ApplicationStore"/> (memoria, 1 réplica) o
/// <see cref="CosmosApplicationRepository"/> (Cosmos DB, varias réplicas), según <c>Persistence:Provider</c>.
/// </summary>
public interface IApplicationRepository
{
    Task<ApplicationModel> AddAsync(CreateApplicationInput input, string userId, bool alwaysRejects, CancellationToken ct = default);
    Task<ApplicationModel?> FindAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<ApplicationStore.Entry>> DuePendingAsync(DateTimeOffset now, CancellationToken ct = default);

    /// <summary>Transición única pending → accepted|rejected. Con varias réplicas, solo una gana.</summary>
    Task<bool> TryResolveAsync(ApplicationStore.Entry entry, string status, CancellationToken ct = default);

    Task<int> CountPendingAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ApplicationStore.Entry>> SnapshotAsync(CancellationToken ct = default);
    Task RestoreAsync(IReadOnlyList<ApplicationStore.Entry> entries, CancellationToken ct = default);
}

/// <summary>
/// Postulaciones en el contenedor <c>applications</c> (clave de partición <c>/id</c>:
/// <c>GET /applications/{id}</c> solo conoce el id). El vencimiento se guarda en milisegundos
/// Unix (<c>dueAtMs</c>) para compararlo numéricamente en la consulta del worker.
/// </summary>
public sealed class CosmosApplicationRepository(Database database, IConfiguration config) : IApplicationRepository
{
    private const int MaxDuePerCycle = 50;
    private static readonly PatchItemRequestOptions StillPending = new() { FilterPredicate = "FROM c WHERE c.model.status = 'pending'" };

    private readonly Container _applications = database.GetContainer("applications");
    private readonly TimeSpan _resolveDelay = TimeSpan.FromSeconds(config.GetValue("Applications:ResolveDelaySeconds", 6));

    public async Task<ApplicationModel> AddAsync(CreateApplicationInput input, string userId, bool alwaysRejects, CancellationToken ct = default)
    {
        var entry = ApplicationStore.NewEntry(input, userId, alwaysRejects, _resolveDelay);
        var doc = ApplicationDocument.From(entry);
        await _applications.CreateItemAsync(doc, new PartitionKey(doc.Id), cancellationToken: ct);
        ApplicationStore.PendingGauge.Inc();
        return entry.Model;
    }

    public async Task<ApplicationModel?> FindAsync(string id, CancellationToken ct = default) =>
        (await _applications.TryReadAsync<ApplicationDocument>(id, new PartitionKey(id), ct))?.Model;

    public async Task<IReadOnlyList<ApplicationStore.Entry>> DuePendingAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var query = new QueryDefinition("SELECT * FROM c WHERE c.model.status = 'pending' AND c.dueAtMs <= @now")
            .WithParameter("@now", now.ToUnixTimeMilliseconds());
        var docs = await _applications.QueryAllAsync<ApplicationDocument>(query, ct, MaxDuePerCycle);
        return docs.Select(d => d.ToEntry()).ToList();
    }

    public async Task<bool> TryResolveAsync(ApplicationStore.Entry entry, string status, CancellationToken ct = default)
    {
        try
        {
            await _applications.PatchItemAsync<ApplicationDocument>(
                entry.Model.Id, new PartitionKey(entry.Model.Id), [PatchOperation.Set("/model/status", status)], StillPending, ct);
            return true;
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false; // otra réplica la resolvió primero, o ya no existe
        }
    }

    /// <summary>Con varias réplicas la métrica se calcula en la base, no con Inc/Dec locales.</summary>
    public async Task<int> CountPendingAsync(CancellationToken ct = default)
    {
        var count = (await _applications.QueryAllAsync<int>(
            new QueryDefinition("SELECT VALUE COUNT(1) FROM c WHERE c.model.status = 'pending'"), ct)).FirstOrDefault();
        ApplicationStore.PendingGauge.Set(count);
        return count;
    }

    public async Task<IReadOnlyList<ApplicationStore.Entry>> SnapshotAsync(CancellationToken ct = default) =>
        (await _applications.QueryAllAsync<ApplicationDocument>(new QueryDefinition("SELECT * FROM c"), ct))
            .Select(d => d.ToEntry()).ToList();

    public async Task RestoreAsync(IReadOnlyList<ApplicationStore.Entry> entries, CancellationToken ct = default)
    {
        var docs = entries.Select(ApplicationDocument.From).ToList();
        await _applications.ReplaceAllAsync(docs, d => d.Id, d => d.Id, "id", ct);
        await CountPendingAsync(ct);
    }

    /// <summary>Documento en Cosmos: <c>id</c> en la raíz (exigido por Cosmos) y el modelo público anidado.</summary>
    public sealed record ApplicationDocument(string Id, string TeamId, ApplicationModel Model, long DueAtMs, bool AlwaysRejects)
    {
        public static ApplicationDocument From(ApplicationStore.Entry e) =>
            new(e.Model.Id, e.Model.TeamId, e.Model, e.DueAt.ToUnixTimeMilliseconds(), e.AlwaysRejects);

        public ApplicationStore.Entry ToEntry() =>
            new(Model, DateTimeOffset.FromUnixTimeMilliseconds(DueAtMs), AlwaysRejects);
    }
}
