using Prometheus;
using TeamForMe.Shared;

// MS.Teams — equipos de cada evento y control de aforo.
// Persistence:Provider=Memory (por defecto): estado en memoria, UNA réplica (escalado vertical).
// Persistence:Provider=Cosmos: estado en Cosmos DB, varias réplicas (escalado horizontal).
// Ver docs/despliegue/PLAN-FASE2-COSMOS.md.
var builder = WebApplication.CreateBuilder(args);
builder.AddCloudDefaults("ms-teams");
if (builder.Configuration.UsesCosmos())
{
    builder.AddTeamForMeCosmos();
    builder.Services.AddSingleton<ITeamRepository, CosmosTeamRepository>();
}
else
{
    builder.Services.AddSingleton<ITeamRepository, TeamStore>();
}

var app = builder.Build();
app.MapCloudDefaults();
await app.Services.GetRequiredService<ITeamRepository>().InitializeAsync();

app.MapGet("/events/{eventId}/teams", async (string eventId, ITeamRepository store, CancellationToken ct) =>
    Results.Ok((await store.ByEventAsync(eventId, ct)).Select(TeamModel.FromState)))
    .WithTags("Equipos")
    .WithSummary("Equipos de un evento")
    .WithDescription("Equipos con su aforo (filled/capacity). Los equipos privados devuelven `members: []`.")
    .Produces<IEnumerable<TeamModel>>();

app.MapGet("/teams/{teamId}", async (string teamId, ITeamRepository store, CancellationToken ct) =>
    await store.FindAsync(teamId, ct) is { } team ? Results.Ok(TeamModel.FromState(team)) : Results.NotFound())
    .WithTags("Equipos")
    .WithSummary("Obtener un equipo")
    .Produces<TeamModel>()
    .Produces(StatusCodes.Status404NotFound);

// --- API interna (servicio a servicio, protegida con X-Internal-Key desde Key Vault) ---
var internalApi = app.MapInternalGroup();

internalApi.MapPost("/teams/{teamId}/reserve", async (string teamId, ITeamRepository store, CancellationToken ct) => await store.ReserveAsync(teamId, ct) switch
{
    ReserveResult.Reserved r => Results.Ok(r.Seat),
    ReserveResult.Full => Results.Conflict(new { error = "team_full", message = "Equipo lleno", teamId }),
    _ => Results.NotFound(),
});

internalApi.MapPost("/teams/{teamId}/release", async (string teamId, ITeamRepository store, CancellationToken ct) =>
    await store.ReleaseAsync(teamId, ct) ? Results.NoContent() : Results.NotFound());

// Copias de seguridad (plan de contingencia, fase 1): estado completo de los equipos.
internalApi.MapGet("/export", async (ITeamRepository store, CancellationToken ct) =>
    Results.Ok(BackupEnvelope<TeamState>.Create("ms-teams", await store.SnapshotAsync(ct))));

internalApi.MapPost("/import", async (BackupEnvelope<TeamState> backup, ITeamRepository store, CancellationToken ct) =>
{
    var error = backup.ValidateFor("ms-teams") ?? TeamStore.Validate(backup.Items);
    if (error is not null)
    {
        return Results.BadRequest(new { error = "invalid_backup", message = error });
    }
    await store.RestoreAsync(backup.Items, ct);
    return Results.Ok(new { restored = backup.Items.Count, exportedAt = backup.ExportedAt });
});

app.Run();

public sealed record TeamMember(string UserId, string Initials, string AvatarColor);

/// <summary>Contrato público: igual al <c>TeamModel</c> del frontend.</summary>
public sealed record TeamModel(
    string Id, string EventId, string Name, string Tag,
    int Capacity, int Filled, bool IsPrivate, IReadOnlyList<TeamMember> Members)
{
    // Regla FR-009: un equipo privado nunca expone a sus integrantes.
    public static TeamModel FromState(TeamState s) =>
        new(s.Id, s.EventId, s.Name, s.Tag, s.Capacity, s.Filled, s.IsPrivate, s.IsPrivate ? [] : s.Members);
}

public sealed class TeamState
{
    public required string Id { get; init; }
    public required string EventId { get; init; }
    public required string Name { get; init; }
    public required string Tag { get; init; }
    public required int Capacity { get; init; }
    public int Filled { get; set; }
    public bool IsPrivate { get; init; }
    public IReadOnlyList<TeamMember> Members { get; init; } = [];
    /// <summary>Solo para demo: las postulaciones a este equipo siempre se rechazan.</summary>
    public bool AlwaysRejects { get; init; }
}

public sealed record SeatReservation(string TeamId, int Filled, int Capacity, bool AlwaysRejects);

public abstract record ReserveResult
{
    public sealed record Reserved(SeatReservation Seat) : ReserveResult;
    public sealed record Full : ReserveResult;
    public sealed record NotFound : ReserveResult;
}

/// <summary>Implementación en memoria (desarrollo, Docker Compose y pruebas): una sola réplica.</summary>
public sealed class TeamStore : ITeamRepository
{
    private static readonly Gauge SeatsFilled = Metrics.CreateGauge(
        "teamforme_team_seats_filled", "Cupos ocupados por equipo.", "team_id", "event_id");
    private static readonly Gauge SeatsCapacity = Metrics.CreateGauge(
        "teamforme_team_seats_capacity", "Cupos totales por equipo.", "team_id", "event_id");

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TeamState> _teams;

    public TeamStore()
    {
        _teams = Seed().ToDictionary(t => t.Id);
        foreach (var t in _teams.Values)
        {
            Publish(t);
        }
    }

    public IReadOnlyList<TeamState> ByEvent(string eventId)
    {
        lock (_gate)
        {
            return _teams.Values.Where(t => t.EventId == eventId).ToList();
        }
    }

    public TeamState? Find(string id)
    {
        lock (_gate)
        {
            return _teams.GetValueOrDefault(id);
        }
    }

    /// <summary>Reserva atómica: <c>filled</c> nunca supera <c>capacity</c> (FR-014 / SC-009).</summary>
    public ReserveResult Reserve(string id)
    {
        lock (_gate)
        {
            if (!_teams.TryGetValue(id, out var team))
            {
                return new ReserveResult.NotFound();
            }
            if (team.Filled >= team.Capacity)
            {
                return new ReserveResult.Full();
            }
            team.Filled++;
            Publish(team);
            return new ReserveResult.Reserved(new SeatReservation(team.Id, team.Filled, team.Capacity, team.AlwaysRejects));
        }
    }

    /// <summary>Libera el cupo cuando una postulación termina rechazada.</summary>
    public bool Release(string id)
    {
        lock (_gate)
        {
            if (!_teams.TryGetValue(id, out var team))
            {
                return false;
            }
            team.Filled = Math.Max(0, team.Filled - 1);
            Publish(team);
            return true;
        }
    }

    /// <summary>Copia del estado actual (objetos nuevos: modificarla no altera el store).</summary>
    public IReadOnlyList<TeamState> Snapshot()
    {
        lock (_gate)
        {
            return _teams.Values.Select(Clone).ToList();
        }
    }

    /// <summary>Error de validación de una copia, o null si se puede restaurar.</summary>
    public static string? Validate(IReadOnlyList<TeamState> teams)
    {
        if (teams.Select(t => t.Id).Distinct().Count() != teams.Count)
        {
            return "Hay equipos con el mismo id.";
        }
        var invalid = teams.FirstOrDefault(t => t.Capacity < 1 || t.Filled < 0 || t.Filled > t.Capacity);
        return invalid is null ? null : $"El equipo '{invalid.Id}' tiene un aforo inválido ({invalid.Filled}/{invalid.Capacity}).";
    }

    /// <summary>Reemplaza todo el estado por la copia (atómico respecto a reservas y liberaciones).</summary>
    public void Restore(IReadOnlyList<TeamState> teams)
    {
        lock (_gate)
        {
            _teams.Clear();
            foreach (var t in teams)
            {
                _teams[t.Id] = Clone(t);
                Publish(t);
            }
        }
    }

    // --- ITeamRepository (en memoria las operaciones son síncronas) ---
    Task ITeamRepository.InitializeAsync(CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<TeamState>> ITeamRepository.ByEventAsync(string eventId, CancellationToken ct) => Task.FromResult(ByEvent(eventId));
    Task<TeamState?> ITeamRepository.FindAsync(string id, CancellationToken ct) => Task.FromResult(Find(id));
    Task<ReserveResult> ITeamRepository.ReserveAsync(string id, CancellationToken ct) => Task.FromResult(Reserve(id));
    Task<bool> ITeamRepository.ReleaseAsync(string id, CancellationToken ct) => Task.FromResult(Release(id));
    Task<IReadOnlyList<TeamState>> ITeamRepository.SnapshotAsync(CancellationToken ct) => Task.FromResult(Snapshot());
    Task ITeamRepository.RestoreAsync(IReadOnlyList<TeamState> teams, CancellationToken ct)
    {
        Restore(teams);
        return Task.CompletedTask;
    }

    private static TeamState Clone(TeamState t) => new()
    {
        Id = t.Id,
        EventId = t.EventId,
        Name = t.Name,
        Tag = t.Tag,
        Capacity = t.Capacity,
        Filled = t.Filled,
        IsPrivate = t.IsPrivate,
        Members = t.Members.ToList(),
        AlwaysRejects = t.AlwaysRejects,
    };

    internal static void Publish(TeamState t)
    {
        SeatsFilled.WithLabels(t.Id, t.EventId).Set(t.Filled);
        SeatsCapacity.WithLabels(t.Id, t.EventId).Set(t.Capacity);
    }

    /// <summary>Datos semilla equivalentes a <c>teams.mock.ts</c> del frontend.</summary>
    internal static IEnumerable<TeamState> Seed() =>
    [
        new() { Id = "team-cloud-cats", EventId = "evt-hackcloud-2026", Name = "Cloud Cats", Tag = "Backend Cloud",
            Capacity = 5, Filled = 3,
            Members = [new("u-2", "ML", "#7C5CFF"), new("u-3", "JR", "#2DDDA6"), new("u-4", "AC", "#F5B14C")] },
        new() { Id = "team-pixel-forge", EventId = "evt-hackcloud-2026", Name = "Pixel Forge", Tag = "Diseño UX/UI",
            Capacity = 4, Filled = 4,
            Members = [new("u-5", "SD", "#FF5D72"), new("u-6", "KP", "#7C5CFF"), new("u-7", "BN", "#2DDDA6"), new("u-8", "TQ", "#F5B14C")] },
        new() { Id = "team-stealth", EventId = "evt-hackcloud-2026", Name = "Stealth Startup", Tag = "Producto",
            Capacity = 6, Filled = 2, IsPrivate = true },
        new() { Id = "team-hard-pass", EventId = "evt-hackcloud-2026", Name = "Hard Pass", Tag = "Machine Learning",
            Capacity = 5, Filled = 1, AlwaysRejects = true,
            Members = [new("u-9", "RV", "#5B3FE0")] },
        new() { Id = "team-open-data", EventId = "evt-datathon-med", Name = "Open Data Collective", Tag = "Data Engineering",
            Capacity = 5, Filled = 2,
            Members = [new("u-10", "FG", "#2DDDA6"), new("u-11", "LM", "#F5B14C")] },
    ];
}
