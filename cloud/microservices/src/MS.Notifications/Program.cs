using System.Collections.Concurrent;
using Prometheus;
using TeamForMe.Shared;

// MS.Notifications — avisos al participante cuando su postulación se resuelve.
// Recibe eventos internos de MS.Applications y los expone por usuario.
// Persistencia (fase 2, docs/despliegue/PLAN-FASE2-COSMOS.md): memoria o Cosmos DB.
var builder = WebApplication.CreateBuilder(args);
builder.AddCloudDefaults("ms-notifications");
if (builder.Configuration.UsesCosmos())
{
    builder.AddTeamForMeCosmos();
    builder.Services.AddSingleton<INotificationRepository, CosmosNotificationRepository>();
}
else
{
    builder.Services.AddSingleton<INotificationRepository, NotificationStore>();
}

var app = builder.Build();
app.MapCloudDefaults();

app.MapGet("/users/{userId}/notifications", async (string userId, INotificationRepository store, CancellationToken ct) =>
    Results.Ok(await store.ForUserAsync(userId, ct)))
    .WithTags("Notificaciones")
    .WithSummary("Notificaciones de un usuario")
    .WithDescription("Avisos generados cuando sus postulaciones se resuelven, del más reciente al más antiguo.")
    .Produces<IReadOnlyList<NotificationModel>>();

var internalApi = app.MapInternalGroup();

internalApi.MapPost("/notifications", async (ApplicationResolvedEvent evt, INotificationRepository store, CancellationToken ct) =>
{
    var created = await store.AddAsync(evt, ct);
    return Results.Created($"/users/{created.UserId}/notifications", created);
});

// Copias de seguridad (plan de contingencia, fase 1).
internalApi.MapGet("/export", async (INotificationRepository store, CancellationToken ct) =>
    Results.Ok(BackupEnvelope<NotificationModel>.Create("ms-notifications", await store.SnapshotAsync(ct))));

internalApi.MapPost("/import", async (BackupEnvelope<NotificationModel> backup, INotificationRepository store, CancellationToken ct) =>
{
    var error = backup.ValidateFor("ms-notifications") ?? NotificationStore.Validate(backup.Items);
    if (error is not null)
    {
        return Results.BadRequest(new { error = "invalid_backup", message = error });
    }
    await store.RestoreAsync(backup.Items, ct);
    return Results.Ok(new { restored = backup.Items.Count, exportedAt = backup.ExportedAt });
});

app.Run();

public sealed record ApplicationResolvedEvent(string UserId, string ApplicationId, string TeamId, string Status);

public sealed record NotificationModel(string Id, string UserId, string Type, string Message, string CreatedAt);

/// <summary>Implementación en memoria (desarrollo, Docker Compose y pruebas): una sola réplica.</summary>
public sealed class NotificationStore : INotificationRepository
{
    private static readonly Counter Sent = Metrics.CreateCounter(
        "teamforme_notifications_created_total", "Notificaciones generadas por tipo.", "type");

    private readonly ConcurrentDictionary<string, ConcurrentQueue<NotificationModel>> _byUser = new();
    private readonly Lock _gate = new();

    /// <summary>
    /// Notificación de un evento. El id es determinista (<c>ntf-&lt;postulación&gt;-&lt;estado&gt;</c>):
    /// si ms-applications reintenta el aviso, no se duplica.
    /// </summary>
    internal static NotificationModel Build(ApplicationResolvedEvent evt)
    {
        var (type, message) = evt.Status switch
        {
            "accepted" => ("application_accepted", $"¡Tu postulación al equipo {evt.TeamId} fue aceptada!"),
            "rejected" => ("application_rejected", $"Tu postulación al equipo {evt.TeamId} no fue aceptada esta vez."),
            _ => ("application_pending", $"Tu postulación al equipo {evt.TeamId} está pendiente."),
        };
        return new NotificationModel(
            $"ntf-{evt.ApplicationId}-{evt.Status}", evt.UserId, type, message, DateTimeOffset.UtcNow.ToString("O"));
    }

    internal static void Count(NotificationModel model) => Sent.WithLabels(model.Type).Inc();

    public NotificationModel Add(ApplicationResolvedEvent evt)
    {
        var model = Build(evt);
        lock (_gate)
        {
            var queue = _byUser.GetOrAdd(evt.UserId, _ => new());
            if (queue.FirstOrDefault(n => n.Id == model.Id) is { } existing)
            {
                return existing;
            }
            queue.Enqueue(model);
        }
        Count(model);
        return model;
    }

    public IReadOnlyList<NotificationModel> ForUser(string userId) =>
        _byUser.TryGetValue(userId, out var queue) ? queue.Reverse().ToList() : [];

    /// <summary>Todas las notificaciones, de la más antigua a la más reciente por usuario.</summary>
    public IReadOnlyList<NotificationModel> Snapshot() =>
        _byUser.Values.SelectMany(queue => queue).ToList();

    /// <summary>Error de validación de una copia, o null si se puede restaurar.</summary>
    public static string? Validate(IReadOnlyList<NotificationModel> items)
    {
        if (items.Any(n => n is null || string.IsNullOrWhiteSpace(n.Id) || string.IsNullOrWhiteSpace(n.UserId)))
        {
            return "Hay notificaciones sin id o sin usuario.";
        }
        return items.Select(n => n.Id).Distinct().Count() == items.Count ? null : "Hay notificaciones con el mismo id.";
    }

    /// <summary>Reemplaza todo el estado por la copia, conservando el orden cronológico.</summary>
    public void Restore(IReadOnlyList<NotificationModel> items)
    {
        lock (_gate)
        {
            _byUser.Clear();
            foreach (var n in items.OrderBy(n => n.CreatedAt, StringComparer.Ordinal))
            {
                _byUser.GetOrAdd(n.UserId, _ => new()).Enqueue(n);
            }
        }
    }

    // --- INotificationRepository (en memoria las operaciones son síncronas) ---
    Task<NotificationModel> INotificationRepository.AddAsync(ApplicationResolvedEvent evt, CancellationToken ct) => Task.FromResult(Add(evt));
    Task<IReadOnlyList<NotificationModel>> INotificationRepository.ForUserAsync(string userId, CancellationToken ct) => Task.FromResult(ForUser(userId));
    Task<IReadOnlyList<NotificationModel>> INotificationRepository.SnapshotAsync(CancellationToken ct) => Task.FromResult(Snapshot());
    Task INotificationRepository.RestoreAsync(IReadOnlyList<NotificationModel> items, CancellationToken ct)
    {
        Restore(items);
        return Task.CompletedTask;
    }
}
