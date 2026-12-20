# 0004. Baja logica y concurrencia optimista

- Estado: Aceptado
- Contexto: los datos de negocio no se eliminan fisicamente y dos clientes pueden editar la misma cuenta a la vez.

## Decision

- Baja logica: `DELETE` marca `deleted_at`; la fila se conserva. Un filtro global de EF Core (`HasQueryFilter(a => a.DeletedAt == null)`) la oculta de toda consulta; solo el guardado del propio agregado usa `IgnoreQueryFilters`. Los indices parciales (`WHERE deleted_at IS NULL`) mantienen el costo de las consultas.
- Concurrencia optimista: `Account.Version` (numero entero) es el token de concurrencia de EF Core (`IsConcurrencyToken`) y lo incrementa el adaptador en cada escritura. Se expone como `ETag`. `PUT` y `PATCH` exigen `If-Match`: `412` si esta desactualizado y `428` si falta. En `DELETE` el `If-Match` es opcional y, si se envia y esta desactualizado, responde `412`. Un conflicto detectado por la base de datos (`DbUpdateConcurrencyException`) se traduce al mismo 412.
- Se eligio un contador propio en lugar de `xmin` de PostgreSQL para que el mismo modelo funcione con SQLite en las pruebas rapidas y para que la version viaje en la cache y en el agregado sin depender de una columna del motor.

## Alternativas descartadas

- Borrado fisico con tabla de auditoria: duplica el dato y complica las restauraciones.
- `xmin`: atado a PostgreSQL; el contador es portable y se prueba en SQLite y en PostgreSQL real (Testcontainers).

## Consecuencias

- (+) Nada se pierde por un borrado y no hay actualizaciones perdidas.
- (-) Las tablas crecen: la purga de filas dadas de baja es una decision de negocio fuera de este arquetipo.
