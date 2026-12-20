# Runbook: rollback de una version

El arquetipo no define como se despliega (lo hace la plataforma), pero el rollback tiene partes que si dependen del servicio: la imagen, el esquema de base de datos y los eventos.

## 1. Decidir

Hacer rollback si tras la publicacion hay errores 5xx sostenidos, `/health/ready` en 503, aumento de `accounts.events.dead_lettered` o fallos de contrato en los consumidores.

## 2. Imagen / aplicacion

1. Volver a la imagen anterior (etiqueta con version patch y digest, ver `Dockerfile` y el historial del registro).
2. Verificar `/health/ready`, los logs sin errores y las metricas de negocio (`accounts.created`, `accounts.outbox.backlog`).

## 3. Base de datos (migraciones EF Core)

Las migraciones estan versionadas en `src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Persistence/Migrations` (ver `migrations.md`). La regla es expandir y luego contraer: una migracion nunca elimina ni renombra en el mismo release en que el codigo deja de usar la columna. Asi la version anterior sigue funcionando con el esquema nuevo y el rollback de la imagen basta.

Si la migracion del release fallo o hay que revertirla:

1. Revisar el estado: `dotnet ef migrations list`.
2. Revertir al estado anterior: `dotnet ef database update <MigracionAnterior> --connection "<cadena>"`.
3. Si la migracion destruyo datos no hay vuelta atras: restaurar desde el backup point-in-time de Azure Database for PostgreSQL a un servidor nuevo y apuntar el servicio a el.

## 4. Eventos

El outbox es compatible hacia atras. Las filas `Pending` creadas por la version nueva con un `schemaVersion` mayor que el que entiende el consumidor deben revisarse antes de reanudar la entrega. Para detener la entrega sin perder eventos hay que dejar al relay sin acceso al broker (retirar el rol `Azure Service Bus Data Sender` de la identidad): las filas se acumulan en `outbox_messages`. No se debe quitar `Messaging__ServiceBus__QueueName`: sin el adaptador el servicio deja de registrar eventos durables.

## 5. Cierre

Registrar el rollback en el incidente (`incidentes.md`) y abrir la correccion con un test que reproduzca el fallo.
