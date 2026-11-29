using System.Net;
using Microsoft.Azure.Cosmos;
using TeamForMe.Shared;

/// <summary>
/// Almacén de notificaciones. <see cref="NotificationStore"/> (memoria) o
/// <see cref="CosmosNotificationRepository"/> (Cosmos DB), según <c>Persistence:Provider</c>.
/// </summary>
public interface INotificationRepository
{
    /// <summary>Idempotente: el mismo evento (postulación + estado) produce siempre la misma notificación.</summary>
    Task<NotificationModel> AddAsync(ApplicationResolvedEvent evt, CancellationToken ct = default);
    Task<IReadOnlyList<NotificationModel>> ForUserAsync(string userId, CancellationToken ct = default);
    Task<IReadOnlyList<NotificationModel>> SnapshotAsync(CancellationToken ct = default);
    Task RestoreAsync(IReadOnlyList<NotificationModel> items, CancellationToken ct = default);
}

/// <summary>
/// Notificaciones en el contenedor <c>notifications</c> (clave de partición <c>/userId</c>: la
/// lectura por usuario es una consulta a una sola partición). El contenedor tiene TTL de 90 días.
/// </summary>
public sealed class CosmosNotificationRepository(Database database) : INotificationRepository
{
    private readonly Container _notifications = database.GetContainer("notifications");

    public async Task<NotificationModel> AddAsync(ApplicationResolvedEvent evt, CancellationToken ct = default)
    {
        var model = NotificationStore.Build(evt);
        try
        {
            await _notifications.CreateItemAsync(model, new PartitionKey(model.UserId), cancellationToken: ct);
            NotificationStore.Count(model);
            return model;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // Reintento de ms-applications: la notificación ya existe; se devuelve la guardada.
            return await _notifications.TryReadAsync<NotificationModel>(model.Id, new PartitionKey(model.UserId), ct) ?? model;
        }
    }

    public async Task<IReadOnlyList<NotificationModel>> ForUserAsync(string userId, CancellationToken ct = default) =>
        await _notifications.QueryAllAsync<NotificationModel>(
            new QueryDefinition("SELECT * FROM c WHERE c.userId = @userId ORDER BY c.createdAt DESC")
                .WithParameter("@userId", userId), ct);

    public async Task<IReadOnlyList<NotificationModel>> SnapshotAsync(CancellationToken ct = default) =>
        await _notifications.QueryAllAsync<NotificationModel>(new QueryDefinition("SELECT * FROM c ORDER BY c.createdAt"), ct);

    public Task RestoreAsync(IReadOnlyList<NotificationModel> items, CancellationToken ct = default) =>
        _notifications.ReplaceAllAsync(items, n => n.Id, n => n.UserId, "userId", ct);
}
