using System.Collections.Concurrent;
using Prometheus;
using TeamForMe.Shared;

// MS.Notifications — avisos al participante cuando su postulación se resuelve.
// Recibe eventos internos de MS.Applications y los expone por usuario.
var builder = WebApplication.CreateBuilder(args);
builder.AddCloudDefaults("ms-notifications");
builder.Services.AddSingleton<NotificationStore>();

var app = builder.Build();
app.MapCloudDefaults();

app.MapGet("/users/{userId}/notifications", (string userId, NotificationStore store) =>
    Results.Ok(store.ForUser(userId)))
    .WithTags("Notificaciones")
    .WithSummary("Notificaciones de un usuario")
    .WithDescription("Avisos generados cuando sus postulaciones se resuelven, del más reciente al más antiguo.")
    .Produces<IReadOnlyList<NotificationModel>>();

var internalApi = app.MapInternalGroup();

internalApi.MapPost("/notifications", (ApplicationResolvedEvent evt, NotificationStore store) =>
{
    var created = store.Add(evt);
    return Results.Created($"/users/{created.UserId}/notifications", created);
});

// Copias de seguridad (plan de contingencia, fase 1).
internalApi.MapGet("/export", (NotificationStore store) =>
    Results.Ok(BackupEnvelope<NotificationModel>.Create("ms-notifications", store.Snapshot())));

internalApi.MapPost("/import", (BackupEnvelope<NotificationModel> backup, NotificationStore store) =>
{
    var error = backup.ValidateFor("ms-notifications") ?? NotificationStore.Validate(backup.Items);
    if (error is not null)
    {
        return Results.BadRequest(new { error = "invalid_backup", message = error });
    }
    store.Restore(backup.Items);
    return Results.Ok(new { restored = backup.Items.Count, exportedAt = backup.ExportedAt });
});

app.Run();

public sealed record ApplicationResolvedEvent(string UserId, string ApplicationId, string TeamId, string Status);

public sealed record NotificationModel(string Id, string UserId, string Type, string Message, string CreatedAt);

public sealed class NotificationStore
{
    private static readonly Counter Sent = Metrics.CreateCounter(
        "teamforme_notifications_created_total", "Notificaciones generadas por tipo.", "type");

    private readonly ConcurrentDictionary<string, ConcurrentQueue<NotificationModel>> _byUser = new();

    public NotificationModel Add(ApplicationResolvedEvent evt)
    {
        var (type, message) = evt.Status switch
        {
            "accepted" => ("application_accepted", $"¡Tu postulación al equipo {evt.TeamId} fue aceptada!"),
            "rejected" => ("application_rejected", $"Tu postulación al equipo {evt.TeamId} no fue aceptada esta vez."),
            _ => ("application_pending", $"Tu postulación al equipo {evt.TeamId} está pendiente."),
        };
        var model = new NotificationModel(
            $"ntf-{Guid.NewGuid():N}"[..16], evt.UserId, type, message, DateTimeOffset.UtcNow.ToString("O"));
        _byUser.GetOrAdd(evt.UserId, _ => new()).Enqueue(model);
        Sent.WithLabels(type).Inc();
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
        _byUser.Clear();
        foreach (var n in items.OrderBy(n => n.CreatedAt, StringComparer.Ordinal))
        {
            _byUser.GetOrAdd(n.UserId, _ => new()).Enqueue(n);
        }
    }
}
