using System.Net;
using System.Text.Json;
using Azure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace TeamForMe.Shared;

/// <summary>
/// Persistencia de los servicios con estado (plan de contingencia, fase 2:
/// docs/despliegue/PLAN-FASE2-COSMOS.md).
/// <list type="bullet">
///   <item><c>Persistence:Provider</c> = <c>Memory</c> (por defecto: desarrollo, Docker Compose y pruebas)
///         o <c>Cosmos</c> (Azure).</item>
///   <item><c>Cosmos:Endpoint</c>: URI de la cuenta. Autenticación con la identidad administrada
///         (<c>AZURE_CLIENT_ID</c>) y RBAC de datos: la cuenta no admite claves.</item>
///   <item><c>Cosmos:Database</c>: base de datos con rendimiento compartido (por defecto <c>teamforme</c>).</item>
/// </list>
/// </summary>
public static class Persistence
{
    public static bool UsesCosmos(this IConfiguration config) =>
        string.Equals(config["Persistence:Provider"], "Cosmos", StringComparison.OrdinalIgnoreCase);

    /// <summary>Registra <see cref="CosmosClient"/> y <see cref="Database"/> como singletons, más un health check.</summary>
    public static WebApplicationBuilder AddTeamForMeCosmos(this WebApplicationBuilder builder)
    {
        var endpoint = builder.Configuration["Cosmos:Endpoint"];
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new InvalidOperationException("Persistence:Provider=Cosmos requiere Cosmos:Endpoint.");
        }
        var databaseName = builder.Configuration["Cosmos:Database"] ?? "teamforme";

        builder.Services.AddSingleton(_ =>
        {
            var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
            {
                ManagedIdentityClientId = builder.Configuration["AZURE_CLIENT_ID"],
            });
            return new CosmosClient(endpoint, credential, new CosmosClientOptions
            {
                ApplicationName = builder.Environment.ApplicationName,
                ConnectionMode = ConnectionMode.Gateway, // HTTPS 443: funciona desde cualquier entorno
                // Mismas convenciones JSON que las Minimal APIs (camelCase): "id" en minúsculas.
                UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web),
            });
        });
        builder.Services.AddSingleton(sp => sp.GetRequiredService<CosmosClient>().GetDatabase(databaseName));

        builder.Services.AddHealthChecks().AddCheck<CosmosHealthCheck>("cosmos", tags: ["ready"]);
        return builder;
    }

    /// <summary>Ejecuta una consulta y devuelve todas las páginas.</summary>
    public static async Task<List<T>> QueryAllAsync<T>(
        this Container container, QueryDefinition query, CancellationToken ct = default, int? maxItems = null)
    {
        var results = new List<T>();
        using var iterator = container.GetItemQueryIterator<T>(query, requestOptions: maxItems is null
            ? null
            : new QueryRequestOptions { MaxItemCount = maxItems });
        while (iterator.HasMoreResults && (maxItems is null || results.Count < maxItems))
        {
            results.AddRange(await iterator.ReadNextAsync(ct));
        }
        return maxItems is null ? results : results.Take(maxItems.Value).ToList();
    }

    /// <summary>Lectura puntual: null si el documento no existe.</summary>
    public static async Task<T?> TryReadAsync<T>(this Container container, string id, PartitionKey pk, CancellationToken ct = default)
        where T : class
    {
        try
        {
            return (await container.ReadItemAsync<T>(id, pk, cancellationToken: ct)).Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Reemplazo total del contenido de un contenedor (importación de copias): upsert de cada
    /// documento y borrado de los que no están en la copia. No es transaccional entre particiones:
    /// el runbook pide restaurar con el tráfico detenido.
    /// </summary>
    public static async Task ReplaceAllAsync<T>(
        this Container container, IReadOnlyList<T> items, Func<T, string> id, Func<T, string> partitionKey,
        string partitionKeyField, CancellationToken ct = default)
    {
        foreach (var item in items)
        {
            await container.UpsertItemAsync(item, new PartitionKey(partitionKey(item)), cancellationToken: ct);
        }
        var keep = items.Select(id).ToHashSet();
        var existing = await container.QueryAllAsync<DocumentKey>(
            new QueryDefinition($"SELECT c.id, c.{partitionKeyField} AS pk FROM c"), ct);
        foreach (var doc in existing.Where(d => !keep.Contains(d.Id)))
        {
            await container.DeleteItemAsync<object>(doc.Id, new PartitionKey(doc.Pk), cancellationToken: ct);
        }
    }

    private sealed record DocumentKey(string Id, string Pk);
}

/// <summary>Disponibilidad: si Cosmos no responde, la réplica sale del balanceo en lugar de devolver 500.</summary>
internal sealed class CosmosHealthCheck(CosmosClient client) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await client.ReadAccountAsync();
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Cosmos DB no disponible", ex);
        }
    }
}
