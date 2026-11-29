# MS.Notifications — avisos al participante

**Código:** `microservices/src/MS.Notifications/Program.cs` · **Puerto:** 8080

## Responsabilidad
Generar y exponer las notificaciones de un usuario cuando su postulación llega a un estado final.

## Endpoints
| Método | Ruta | Respuesta |
|---|---|---|
| GET | `/users/{userId}/notifications` | `NotificationModel[]` (más reciente primero) |
| POST | `/internal/notifications` | 201 · requiere `X-Internal-Key` |

Evento interno recibido:
```json
{ "userId": "u-1", "applicationId": "app-1a2b...", "teamId": "team-cloud-cats", "status": "accepted" }
```
Notificación generada:
```json
{ "id": "ntf-...", "userId": "u-1", "type": "application_accepted",
  "message": "¡Tu postulación al equipo team-cloud-cats fue aceptada!", "createdAt": "2026-10-25T..." }
```

## Métricas
`teamforme_notifications_created_total{type}`.

## Escalado y evolución
**Persistencia (fase 2):** con `Persistence:Provider=Cosmos`, contenedor `notifications`
(partición `/userId`, TTL de 90 días) y 1–3 réplicas. Con `Memory` (por defecto), 1 réplica.
El id es determinista (`ntf-<postulación>-<estado>`): si ms-applications reintenta el aviso, la
notificación no se duplica (409 en Cosmos → se devuelve la existente).

Evolución: suscribirse a un *topic* de Azure Service Bus (`application-resolved`) y enviar correo con
**Azure Communication Services** (credenciales en Key Vault).
