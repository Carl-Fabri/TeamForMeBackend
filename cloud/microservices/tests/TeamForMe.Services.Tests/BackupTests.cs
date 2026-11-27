using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TeamForMe.Shared;
using Xunit;

namespace TeamForMe.Services.Tests;

public class TeamStoreBackupTests
{
    [Fact]
    public void Snapshot_es_una_copia_independiente()
    {
        var store = new TeamStore();
        var snapshot = store.Snapshot();

        snapshot[0].Filled = 0;

        Assert.NotEqual(0, store.Find(snapshot[0].Id)!.Filled);
    }

    [Fact]
    public void Restore_reemplaza_el_estado_y_respeta_el_aforo()
    {
        var store = new TeamStore();
        var full = new TeamState { Id = "t1", EventId = "e1", Name = "Uno", Tag = "x", Capacity = 2, Filled = 2 };

        store.Restore([full]);

        Assert.Null(store.Find("team-cloud-cats"));
        Assert.Equal(2, store.Find("t1")!.Filled);
        Assert.IsType<ReserveResult.Full>(store.Reserve("t1"));
    }

    [Fact]
    public void Validate_rechaza_aforo_invalido_e_ids_duplicados()
    {
        var over = new TeamState { Id = "t1", EventId = "e1", Name = "Uno", Tag = "x", Capacity = 2, Filled = 3 };
        var ok = new TeamState { Id = "t2", EventId = "e1", Name = "Dos", Tag = "x", Capacity = 2, Filled = 1 };

        Assert.Contains("aforo inválido", TeamStore.Validate([over]));
        Assert.Contains("mismo id", TeamStore.Validate([ok, ok]));
        Assert.Null(TeamStore.Validate([ok]));
    }

    [Fact]
    public void La_copia_sobrevive_al_viaje_por_JSON()
    {
        var source = new TeamStore();
        source.Reserve("team-cloud-cats");
        var json = JsonSerializer.Serialize(BackupEnvelope<TeamState>.Create("ms-teams", source.Snapshot()), Json.Web);

        var backup = JsonSerializer.Deserialize<BackupEnvelope<TeamState>>(json, Json.Web)!;
        var target = new TeamStore();
        target.Restore(backup.Items);

        Assert.Null(backup.ValidateFor("ms-teams"));
        Assert.Equal(source.Find("team-cloud-cats")!.Filled, target.Find("team-cloud-cats")!.Filled);
        Assert.Equal(source.Find("team-cloud-cats")!.Members.Count, target.Find("team-cloud-cats")!.Members.Count);
    }
}

public class ApplicationStoreBackupTests
{
    private static ApplicationStore NewStore() =>
        new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Applications:ResolveDelaySeconds"] = "0" })
            .Build());

    private static readonly CreateApplicationInput Input = new("t1", "Ana", "ana@example.com", "QA", "Probar");

    [Fact]
    public void Restore_conserva_las_pendientes_para_el_worker()
    {
        var source = NewStore();
        var created = source.Add(Input, "u-1", alwaysRejects: false);

        var target = NewStore();
        target.Restore(source.Snapshot());

        Assert.Equal("pending", target.Find(created.Id)!.Status);
        Assert.Single(target.DuePending(DateTimeOffset.UtcNow.AddSeconds(1)));
    }

    [Fact]
    public void Validate_rechaza_estados_desconocidos()
    {
        var store = NewStore();
        store.Add(Input, "u-1", alwaysRejects: false);
        var entry = store.Snapshot()[0];
        var broken = entry with { Model = entry.Model with { Status = "lost" } };

        Assert.Contains("estado inválido", ApplicationStore.Validate([broken]));
        Assert.Null(ApplicationStore.Validate([entry]));
    }
}

public class NotificationStoreBackupTests
{
    [Fact]
    public void Restore_conserva_el_orden_por_usuario()
    {
        var source = new NotificationStore();
        source.Add(new ApplicationResolvedEvent("u-1", "a1", "t1", "accepted"));
        source.Add(new ApplicationResolvedEvent("u-1", "a2", "t2", "rejected"));
        source.Add(new ApplicationResolvedEvent("u-2", "a3", "t1", "accepted"));

        var target = new NotificationStore();
        target.Restore(source.Snapshot());

        Assert.Equal(source.ForUser("u-1").Select(n => n.Id), target.ForUser("u-1").Select(n => n.Id));
        Assert.Single(target.ForUser("u-2"));
    }

    [Fact]
    public void Validate_rechaza_ids_duplicados()
    {
        var n = new NotificationModel("ntf-1", "u-1", "application_accepted", "ok", "2026-11-26T00:00:00Z");
        Assert.Contains("mismo id", NotificationStore.Validate([n, n]));
    }
}

public class BackupEnvelopeTests
{
    [Fact]
    public void Rechaza_copias_de_otro_servicio_o_version()
    {
        var envelope = BackupEnvelope<string>.Create("ms-teams", ["x"]);

        Assert.Contains("ms-teams", envelope.ValidateFor("ms-notifications"));
        Assert.Contains("Versión", (envelope with { SchemaVersion = 99 }).ValidateFor("ms-teams"));
        Assert.Null(envelope.ValidateFor("ms-teams"));
    }
}

/// <summary>Mismas opciones JSON que usan las Minimal APIs (camelCase).</summary>
internal static class Json
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
