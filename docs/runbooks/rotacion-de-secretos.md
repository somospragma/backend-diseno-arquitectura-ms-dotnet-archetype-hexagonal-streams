# Runbook: rotacion de secretos

Los secretos viven en Azure Key Vault y el servicio los lee con su identidad administrada (`DefaultAzureCredential`). El proveedor de configuracion vuelve a leerlos cada `KeyVault__ReloadIntervalMinutes` (5 por defecto), por lo que una rotacion no requiere reiniciar. Sin `KeyVault__Uri` (entorno local) se usan variables de entorno.

## Secretos del servicio

| Secreto en Key Vault | Configuracion | Notas |
|---|---|---|
| `ConnectionStrings--Accounts` | `ConnectionStrings:Accounts` | Cadena de PostgreSQL con credenciales. |
| `ConnectionStrings--Redis` | `ConnectionStrings:Redis` | Cadena con la clave de acceso de Azure Cache for Redis (adaptador opcional). |

Service Bus y Key Vault se acceden con identidad administrada: no hay secreto que rotar. `Messaging__ServiceBus__ConnectionString` solo existe para el emulador local y no debe usarse en Azure.

Importante: la cadena de PostgreSQL se lee al construir el pool de conexiones. Una conexion ya abierta conserva la credencial anterior hasta que el pool la recicla (`Persistence__ConnectionIdleLifetimeSeconds`, 300 s por defecto). Por eso se rota con las dos credenciales validas a la vez.

## Procedimiento (rotacion sin caida) para PostgreSQL

1. Crear la nueva credencial en PostgreSQL (segundo usuario o segunda contrasena) sin retirar la anterior.
2. Crear una nueva version del secreto `ConnectionStrings--Accounts` en Key Vault con la nueva credencial.
3. Esperar el intervalo de recarga mas el tiempo de reciclado del pool, o reiniciar las replicas una a una si hay prisa.
4. Verificar: `/health/ready` en 200, sin errores `ACC-503-003` y conexiones activas con la credencial nueva (`SELECT usename, count(*) FROM pg_stat_activity GROUP BY 1;`).
5. Retirar la credencial anterior en PostgreSQL.

## Procedimiento para Redis

1. Regenerar la clave secundaria en Azure Cache for Redis y ponerla en una nueva version de `ConnectionStrings--Redis`.
2. Reiniciar las replicas (el cliente de Redis no recrea la conexion al cambiar la cadena). Mientras tanto la cache degrada sin afectar a la API.
3. Regenerar despues la clave primaria.

## Si se sospecha una fuga

1. Rotar de inmediato siguiendo el procedimiento anterior y retirar la credencial comprometida sin esperar.
2. Revisar los logs de acceso del recurso afectado y abrir un incidente (`incidentes.md`).
3. Ejecutar `gitleaks` sobre el historial si el origen pudo ser el repositorio (el workflow `ci.yml` ya lo ejecuta en cada cambio).
