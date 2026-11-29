using System.Collections.Concurrent;
using System.Net;
using System.Net.Mail;
using Prometheus;
using TeamForMe.Shared;

// MS.Applications — postulaciones a equipos y su resolución asíncrona.
// Flujo: POST → reserva cupo en MS.Teams → registro "pending" → tras N segundos un worker
// la resuelve (accepted / rejected) → avisa a MS.Notifications y, si se rechaza, libera el cupo.
var builder = WebApplication.CreateBuilder(args);
builder.AddCloudDefaults("ms-applications");

// Persistencia (fase 2, docs/despliegue/PLAN-FASE2-COSMOS.md): memoria (1 réplica) o Cosmos DB (varias).
if (builder.Configuration.UsesCosmos())
{
    builder.AddTeamForMeCosmos();
    builder.Services.AddSingleton<IApplicationRepository, CosmosApplicationRepository>();
}
else
{
    builder.Services.AddSingleton<IApplicationRepository, ApplicationStore>();
}
builder.Services.AddHostedService<ApplicationResolver>();

// Clientes HTTP con resiliencia (TeamForMe.Shared/Resilience.cs): timeouts, reintentos con
// backoff exponencial + jitter y circuit breaker. Los reintentos se desactivan para POST
// porque no son idempotentes.
builder.Services.AddHttpClient<TeamsClient>((sp, client) =>
    {
        var config = sp.GetRequiredService<IConfiguration>();
        client.BaseAddress = new Uri(config["Services:Teams"] ?? "http://ms-teams:8080");
        InternalApiKey.AttachInternalKey(client, config);
    })
    .AddTeamForMeResilience("ms-teams");

builder.Services.AddHttpClient<NotificationsClient>((sp, client) =>
    {
        var config = sp.GetRequiredService<IConfiguration>();
        client.BaseAddress = new Uri(config["Services:Notifications"] ?? "http://ms-notifications:8080");
        InternalApiKey.AttachInternalKey(client, config);
    })
    .AddTeamForMeResilience("ms-notifications");

var app = builder.Build();
app.MapCloudDefaults();

app.MapPost("/applications", (CreateApplicationInput input, HttpRequest req, TeamsClient teams, IApplicationRepository store, CancellationToken ct) =>
    ApplicationEndpoints.Create(input, req, teams, store, ct))
    .WithTags("Postulaciones")
    .WithSummary("Crear una postulación")
    .WithDescription("Reserva un cupo en el equipo `teamId` y crea la postulación en estado `pending`. Usuario: cabecera X-User-Id (por defecto u-1).")
    .Produces<ApplicationModel>(StatusCodes.Status201Created)
    .ProducesValidationProblem()
    .Produces(StatusCodes.Status404NotFound)
    .Produces(StatusCodes.Status409Conflict);

app.MapPost("/teams/{teamId}/applications", (string teamId, CreateApplicationInput input, HttpRequest req, TeamsClient teams, IApplicationRepository store, CancellationToken ct) =>
    ApplicationEndpoints.Create(input with { TeamId = teamId }, req, teams, store, ct))
    .WithTags("Postulaciones")
    .WithSummary("Postularse a un equipo")
    .WithDescription("Igual que `POST /applications`, con el equipo en la ruta. 409 `team_full` si no quedan cupos; a los segundos pasa a `accepted` o `rejected`.")
    .Produces<ApplicationModel>(StatusCodes.Status201Created)
    .ProducesValidationProblem()
    .Produces(StatusCodes.Status404NotFound)
    .Produces(StatusCodes.Status409Conflict);

app.MapGet("/applications/{id}", async (string id, IApplicationRepository store, CancellationToken ct) =>
    await store.FindAsync(id, ct) is { } found ? Results.Ok(found) : Results.NotFound())
    .WithTags("Postulaciones")
    .WithSummary("Estado de una postulación")
    .WithDescription("Consultar periódicamente (polling) hasta que `status` deje de ser `pending`.")
    .Produces<ApplicationModel>()
    .Produces(StatusCodes.Status404NotFound);

// --- API interna: copias de seguridad (plan de contingencia, fase 1) ---
var internalApi = app.MapInternalGroup();

internalApi.MapGet("/export", async (IApplicationRepository store, CancellationToken ct) =>
    Results.Ok(BackupEnvelope<ApplicationStore.Entry>.Create("ms-applications", await store.SnapshotAsync(ct))));

internalApi.MapPost("/import", async (BackupEnvelope<ApplicationStore.Entry> backup, IApplicationRepository store, CancellationToken ct) =>
{
    var error = backup.ValidateFor("ms-applications") ?? ApplicationStore.Validate(backup.Items);
    if (error is not null)
    {
        return Results.BadRequest(new { error = "invalid_backup", message = error });
    }
    await store.RestoreAsync(backup.Items, ct);
    return Results.Ok(new { restored = backup.Items.Count, exportedAt = backup.ExportedAt });
});

app.Run();

public sealed record CreateApplicationInput(string TeamId, string FullName, string Email, string Role, string Motivation);

public sealed record ApplicationModel(
    string Id, string TeamId, string UserId, string FullName, string Email,
    string Role, string Motivation, string Status, string CreatedAt);

public static class ApplicationEndpoints
{
    private static readonly Counter Created = Metrics.CreateCounter(
        "teamforme_applications_created_total", "Postulaciones creadas.", "team_id");
    private static readonly Counter RejectedFull = Metrics.CreateCounter(
        "teamforme_applications_team_full_total", "Postulaciones rechazadas al instante por equipo lleno.", "team_id");

    public static async Task<IResult> Create(
        CreateApplicationInput input, HttpRequest req, TeamsClient teams, IApplicationRepository store, CancellationToken ct)
    {
        var errors = Validate(input);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var seat = await teams.ReserveAsync(input.TeamId, ct);
        switch (seat.Outcome)
        {
            case ReserveOutcome.NotFound:
                return Results.NotFound(new { error = "team_not_found", teamId = input.TeamId });
            case ReserveOutcome.Full:
                RejectedFull.WithLabels(input.TeamId).Inc();
                return Results.Conflict(new { error = "team_full", message = "Equipo lleno", teamId = input.TeamId });
        }

        var userId = req.Headers["X-User-Id"].FirstOrDefault() ?? "u-1";
        var created = await store.AddAsync(input, userId, seat.AlwaysRejects, ct);
        Created.WithLabels(input.TeamId).Inc();
        return Results.Created($"/applications/{created.Id}", created);
    }

    private static Dictionary<string, string[]> Validate(CreateApplicationInput i)
    {
        var errors = new Dictionary<string, string[]>();
        void Require(string field, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) errors[field] = ["Campo obligatorio."];
        }
        Require("teamId", i.TeamId);
        Require("fullName", i.FullName);
        Require("email", i.Email);
        Require("role", i.Role);
        Require("motivation", i.Motivation);
        if (!errors.ContainsKey("email") && !MailAddress.TryCreate(i.Email, out _))
        {
            errors["email"] = ["Email inválido."];
        }
        return errors;
    }
}

/// <summary>Implementación en memoria (desarrollo, Docker Compose y pruebas): una sola réplica.</summary>
public sealed class ApplicationStore : IApplicationRepository
{
    internal static readonly Gauge PendingGauge = Metrics.CreateGauge(
        "teamforme_applications_pending", "Postulaciones pendientes de resolución (cola de trabajo).");
    private static Gauge Pending => PendingGauge;

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly TimeSpan _resolveDelay;

    public ApplicationStore(IConfiguration config)
    {
        _resolveDelay = TimeSpan.FromSeconds(config.GetValue("Applications:ResolveDelaySeconds", 6));
    }

    /// <summary>Postulación nueva en estado pending (compartido con la implementación de Cosmos).</summary>
    internal static Entry NewEntry(CreateApplicationInput input, string userId, bool alwaysRejects, TimeSpan resolveDelay)
    {
        var model = new ApplicationModel(
            $"app-{Guid.NewGuid():N}"[..16], input.TeamId, userId, input.FullName.Trim(), input.Email.Trim(),
            input.Role.Trim(), input.Motivation.Trim(), "pending", DateTimeOffset.UtcNow.ToString("O"));
        return new Entry(model, DateTimeOffset.UtcNow + resolveDelay, alwaysRejects);
    }

    public ApplicationModel Add(CreateApplicationInput input, string userId, bool alwaysRejects)
    {
        var entry = NewEntry(input, userId, alwaysRejects, _resolveDelay);
        _entries[entry.Model.Id] = entry;
        Pending.Inc();
        return entry.Model;
    }

    public ApplicationModel? Find(string id) => _entries.TryGetValue(id, out var e) ? e.Model : null;

    public IReadOnlyList<Entry> DuePending(DateTimeOffset now) =>
        _entries.Values.Where(e => e.Model.Status == "pending" && e.DueAt <= now).ToList();

    /// <summary>Transición única pending → accepted|rejected; los estados finales no cambian.</summary>
    public bool TryResolve(Entry entry, string status)
    {
        var resolved = entry with { Model = entry.Model with { Status = status } };
        if (_entries.TryUpdate(entry.Model.Id, resolved, entry))
        {
            Pending.Dec();
            return true;
        }
        return false;
    }

    /// <summary>Copia del estado actual, incluidas las pendientes con su vencimiento.</summary>
    public IReadOnlyList<Entry> Snapshot() => _entries.Values.ToList();

    private static readonly string[] ValidStatuses = ["pending", "accepted", "rejected"];

    /// <summary>Error de validación de una copia, o null si se puede restaurar.</summary>
    public static string? Validate(IReadOnlyList<Entry> entries)
    {
        if (entries.Any(e => e?.Model is null || string.IsNullOrWhiteSpace(e.Model.Id)))
        {
            return "Hay postulaciones sin id.";
        }
        if (entries.Select(e => e.Model.Id).Distinct().Count() != entries.Count)
        {
            return "Hay postulaciones con el mismo id.";
        }
        var invalid = entries.FirstOrDefault(e => !ValidStatuses.Contains(e.Model.Status));
        return invalid is null ? null : $"La postulación '{invalid.Model.Id}' tiene un estado inválido ('{invalid.Model.Status}').";
    }

    /// <summary>
    /// Reemplaza todo el estado por la copia. Las pendientes conservan su vencimiento: si ya pasó,
    /// el worker las resuelve en su siguiente ciclo.
    /// </summary>
    public void Restore(IReadOnlyList<Entry> entries)
    {
        _entries.Clear();
        foreach (var e in entries)
        {
            _entries[e.Model.Id] = e;
        }
        Pending.Set(entries.Count(e => e.Model.Status == "pending"));
    }

    // --- IApplicationRepository (en memoria las operaciones son síncronas) ---
    Task<ApplicationModel> IApplicationRepository.AddAsync(CreateApplicationInput input, string userId, bool alwaysRejects, CancellationToken ct) =>
        Task.FromResult(Add(input, userId, alwaysRejects));
    Task<ApplicationModel?> IApplicationRepository.FindAsync(string id, CancellationToken ct) => Task.FromResult(Find(id));
    Task<IReadOnlyList<Entry>> IApplicationRepository.DuePendingAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(DuePending(now));
    Task<bool> IApplicationRepository.TryResolveAsync(Entry entry, string status, CancellationToken ct) => Task.FromResult(TryResolve(entry, status));
    Task<int> IApplicationRepository.CountPendingAsync(CancellationToken ct) =>
        Task.FromResult(_entries.Values.Count(e => e.Model.Status == "pending"));
    Task<IReadOnlyList<Entry>> IApplicationRepository.SnapshotAsync(CancellationToken ct) => Task.FromResult(Snapshot());
    Task IApplicationRepository.RestoreAsync(IReadOnlyList<Entry> entries, CancellationToken ct)
    {
        Restore(entries);
        return Task.CompletedTask;
    }

    public sealed record Entry(ApplicationModel Model, DateTimeOffset DueAt, bool AlwaysRejects);
}

/// <summary>
/// Worker que simula el broker: cada segundo resuelve las postulaciones vencidas.
/// En producción se reemplazaría por una cola (Azure Service Bus / RabbitMQ) y el
/// número de workers escalaría según la longitud de la cola (KEDA).
/// </summary>
public sealed class ApplicationResolver(
    IApplicationRepository store, IServiceScopeFactory scopes, ILogger<ApplicationResolver> logger) : BackgroundService
{
    private static readonly Counter Resolved = Metrics.CreateCounter(
        "teamforme_applications_resolved_total", "Postulaciones resueltas por estado.", "status");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var entry in await store.DuePendingAsync(DateTimeOffset.UtcNow, stoppingToken))
                {
                    // Regla determinista: los equipos marcados "alwaysRejects" rechazan; el resto acepta.
                    var status = entry.AlwaysRejects ? "rejected" : "accepted";
                    // Con varias réplicas todas ven la misma postulación vencida; la escritura
                    // condicional deja ganar a una sola, que es la única que avisa y libera el cupo.
                    if (!await store.TryResolveAsync(entry, status, stoppingToken))
                    {
                        continue;
                    }
                    Resolved.WithLabels(status).Inc();
                    await NotifyAsync(entry.Model with { Status = status }, stoppingToken);
                }
                if (++tick % 15 == 0)
                {
                    await store.CountPendingAsync(stoppingToken); // gauge con el valor de la base
                }
            }
            // Base de datos no disponible: se reintenta en el siguiente ciclo sin tumbar el worker.
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Ciclo del worker fallido; se reintenta");
            }
        }
    }

    private async Task NotifyAsync(ApplicationModel app, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        try
        {
            await scope.ServiceProvider.GetRequiredService<NotificationsClient>().ApplicationResolvedAsync(app, ct);
            if (app.Status == "rejected")
            {
                await scope.ServiceProvider.GetRequiredService<TeamsClient>().ReleaseAsync(app.TeamId, ct);
            }
        }
        // Fallos de red, timeouts o circuito abierto: la postulación ya quedó resuelta,
        // solo se pierde el efecto secundario (se registra para observabilidad).
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "No se pudo propagar la resolución de {ApplicationId}", app.Id);
        }
    }
}

public enum ReserveOutcome { Reserved, Full, NotFound }

public sealed record SeatResult(ReserveOutcome Outcome, bool AlwaysRejects);

public sealed class TeamsClient(HttpClient http)
{
    private sealed record SeatReservation(string TeamId, int Filled, int Capacity, bool AlwaysRejects);

    public async Task<SeatResult> ReserveAsync(string teamId, CancellationToken ct)
    {
        using var res = await http.PostAsync($"/internal/teams/{Uri.EscapeDataString(teamId)}/reserve", null, ct);
        switch (res.StatusCode)
        {
            case HttpStatusCode.Conflict:
                return new SeatResult(ReserveOutcome.Full, false);
            case HttpStatusCode.NotFound:
                return new SeatResult(ReserveOutcome.NotFound, false);
        }
        res.EnsureSuccessStatusCode();
        var seat = await res.Content.ReadFromJsonAsync<SeatReservation>(ct);
        return new SeatResult(ReserveOutcome.Reserved, seat?.AlwaysRejects ?? false);
    }

    public async Task ReleaseAsync(string teamId, CancellationToken ct)
    {
        using var res = await http.PostAsync($"/internal/teams/{Uri.EscapeDataString(teamId)}/release", null, ct);
        res.EnsureSuccessStatusCode();
    }
}

public sealed class NotificationsClient(HttpClient http)
{
    public async Task ApplicationResolvedAsync(ApplicationModel app, CancellationToken ct)
    {
        using var res = await http.PostAsJsonAsync("/internal/notifications",
            new { userId = app.UserId, applicationId = app.Id, teamId = app.TeamId, status = app.Status }, ct);
        res.EnsureSuccessStatusCode();
    }
}
