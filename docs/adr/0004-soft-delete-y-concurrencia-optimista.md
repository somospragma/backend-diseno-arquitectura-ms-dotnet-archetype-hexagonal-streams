# 0004. Baja logica y concurrencia optimista

- Estado: Aceptado
- Contexto: los datos de negocio no se eliminan fisicamente y dos clientes pueden editar la misma cuenta a la vez.

## Decision

- Baja logica: `DELETE` marca `deleted_at`; la fila se conserva. Un filtro global de EF Core (`HasQueryFilter(a => a.DeletedAt == null)`) la oculta de toda consulta; solo el guardado del propio agregado usa `IgnoreQueryFilters`. Los indices parciales (`WHERE deleted_at IS NULL`) mantienen el costo de las consultas.
- Concurrencia optimista: la version es un detalle de persistencia. El agregado `Account` no la conoce. La guardan las entidades de los adaptadores (`version` en PostgreSQL, con `IsConcurrencyToken`; `Version` en el documento de Cosmos) y fuera de ellos solo viaja una `Revision` opaca junto al agregado (`Versioned<Account>`, definida en los puertos).
- El repositorio separa `AddAsync` (cuenta nueva) de `UpdateAsync(cuenta, revisionEsperada)`. Los casos de uso comparan la revision que envia el cliente con la actual antes de modificar.
- La revision se expone como `ETag`. `PUT` y `PATCH` exigen `If-Match`: `412` si esta desactualizado y `428` si falta. En `DELETE` el `If-Match` es opcional y, si se envia y esta desactualizado, responde `412`. Un conflicto detectado por la base de datos (`DbUpdateConcurrencyException`) se traduce al mismo 412.
- Se eligio un contador propio en lugar de `xmin` de PostgreSQL para que el mismo modelo funcione con SQLite en las pruebas rapidas sin depender de una columna del motor.

## Alternativas descartadas

- Borrado fisico con tabla de auditoria: duplica el dato y complica las restauraciones.
- `xmin`: atado a PostgreSQL; el contador es portable y se prueba en SQLite y en PostgreSQL real (Testcontainers).

## Consecuencias

- (+) Nada se pierde por un borrado y no hay actualizaciones perdidas.
- (-) Las tablas crecen: la purga de filas dadas de baja es una decision de negocio fuera de este arquetipo.
