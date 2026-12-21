# Runbook: dependencia caida

Sintoma: `/health/ready` responde 503, suben los 503 de la API o aparecen errores en logs con los codigos `ACC-503-001` (broker), `ACC-503-002` (credit score) o `ACC-503-003` (base de datos).

## 1. Identificar cual dependencia falla

```bash
curl -s -o /dev/null -w '%{http_code}\n' https://<host>/health/ready   # 503: al menos una dependencia no responde
```

El cuerpo no detalla nada a proposito. Mirar los logs filtrando por la categoria `Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService` (el nombre del check es `postgres`, `redis` o `servicebus`) o por el campo `code` del ProblemDetails:

| Codigo / check | Dependencia | Impacto | Comportamiento del servicio |
|---|---|---|---|
| `postgres` / `ACC-503-003` | Azure Database for PostgreSQL | Total: sin lecturas ni escrituras | La API responde 503; el relay del outbox registra el error y reintenta en el siguiente ciclo |
| `redis` | Azure Cache for Redis | Ninguno funcional, mayor latencia | La cache degrada en silencio (log de aviso) y el check queda en `Degraded`; las lecturas van a la base de datos |
| `servicebus` / `ACC-503-001` | Azure Service Bus | Los eventos durables no salen | La API sigue funcionando: los eventos quedan en `outbox_messages` y se envian al recuperarse. Tras 5 fallos seguidos el check queda en `Degraded` |
| credit score / `ACC-503-002` | Proveedor externo | Solo `GET .../credit-score` | 503 en ese endpoint; el circuit breaker evita saturar al proveedor y el bulkhead rechaza el exceso de llamadas |

Los clientes SSE no dependen de ninguna de estas dependencias: el hub en proceso sigue difundiendo los eventos confirmados.

## 2. Acciones por dependencia

PostgreSQL

1. Revisar el estado del servidor en Azure Portal (Resource health, failover, mantenimiento).
2. Confirmar conectividad y credenciales (Key Vault `ConnectionStrings--Accounts`; ver `rotacion-de-secretos.md` si cambio).
3. Si el pool esta agotado, escalar replicas con cuidado: `Persistence__MaxPoolSize` x replicas no debe superar `max_connections` del servidor.
4. No reiniciar el servicio como primera accion: al volver la base de datos los reintentos (`EnableRetryOnFailure`) se recuperan solos.

Redis

1. Revisar Azure Cache for Redis. El servicio no necesita intervencion; vigilar la latencia de PostgreSQL por la carga adicional.

Service Bus

1. Revisar la cola en Azure Portal y que la identidad administrada tenga el rol `Azure Service Bus Data Sender`.
2. Medir la acumulacion: `SELECT count(*) FROM outbox_messages WHERE state = 'Pending';` o la metrica `accounts.outbox.backlog`.
3. Cuando el broker vuelve, el relay drena solo. Si hay entradas `DeadLettered`, seguir `dlq-outbox.md`.

Credit score

1. Confirmar con el proveedor. No hay accion local: el circuit breaker se cierra cuando el proveedor responde.

## 3. Verificacion de recuperacion

- `/health/ready` vuelve a 200.
- `accounts.outbox.backlog` tiende a 0.
- Las alarmas de errores 5xx y de latencia vuelven a la normalidad.

## 4. Despues del incidente

Registrar el incidente segun `incidentes.md` y revisar si algun timeout o limite (`Persistence__*`, `Cache__*`, `CreditScore__*`, `Messaging__ServiceBus__*`) necesita ajuste.
