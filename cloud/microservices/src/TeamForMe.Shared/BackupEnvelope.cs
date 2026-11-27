namespace TeamForMe.Shared;

/// <summary>
/// Formato de las copias de seguridad que exportan los servicios con estado en memoria
/// (<c>GET /internal/export</c>) y que aceptan de vuelta (<c>POST /internal/import</c>).
/// Lo usan <c>cloud/scripts/backup/backup.ps1</c>, <c>restore.ps1</c> y el workflow
/// <c>backup.yml</c> (plan de contingencia, fase 1).
/// </summary>
/// <param name="Service">Servicio de origen; la importación rechaza copias de otro servicio.</param>
/// <param name="SchemaVersion">Versión del formato de <paramref name="Items"/>.</param>
public sealed record BackupEnvelope<T>(string Service, int SchemaVersion, DateTimeOffset ExportedAt, IReadOnlyList<T> Items)
{
    public const int CurrentSchemaVersion = 1;

    public static BackupEnvelope<T> Create(string service, IReadOnlyList<T> items) =>
        new(service, CurrentSchemaVersion, DateTimeOffset.UtcNow, items);

    /// <summary>Motivo por el que la copia no se puede importar en <paramref name="service"/>, o null si es válida.</summary>
    public string? ValidateFor(string service)
    {
        if (!string.Equals(Service, service, StringComparison.Ordinal))
        {
            return $"La copia es de '{Service}', no de '{service}'.";
        }
        if (SchemaVersion != CurrentSchemaVersion)
        {
            return $"Versión de formato {SchemaVersion} no soportada (se espera {CurrentSchemaVersion}).";
        }
        return Items is null ? "La copia no tiene 'items'." : null;
    }
}
