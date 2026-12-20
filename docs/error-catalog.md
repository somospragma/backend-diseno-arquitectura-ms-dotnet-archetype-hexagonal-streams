# Catalogo de codigos de error

Los errores se responden como ProblemDetails (RFC 7807) con el codigo de negocio en la extension `code`. Los consumidores deben reaccionar al `code`, no al texto. Un codigo publicado no cambia de significado ni se reutiliza; cambiarlo es un cambio incompatible (`api-compatibility.md`). `ErrorCatalogDocument_ListsEveryCodeOfTheCatalog` y `ErrorCodes_AreStable_AndNeverChange` mantienen este documento y el codigo alineados.

Formato: `ACC-<estado HTTP>-<secuencia>`.

| Codigo | HTTP | Significado | Cuando ocurre |
|---|---|---|---|
| `ACC-400-001` | 400 | Validacion de la peticion fallida | Campo ausente o fuera de formato, JSON malformado, cuerpo demasiado grande, cursor invalido |
| `ACC-401-001` | 401 | Se requiere autenticacion | Sin token, token expirado o con firma, emisor o audiencia invalidos |
| `ACC-403-001` | 403 | El llamador no puede realizar la operacion | Falta el App Role `Accounts.Admin` (por ejemplo en `DELETE`) |
| `ACC-404-001` | 404 | Cuenta no encontrada | No existe, fue dada de baja, el id es invalido o pertenece a otro usuario |
| `ACC-409-001` | 409 | La cuenta ya existe | Violacion de unicidad al crear |
| `ACC-409-002` | 409 | Peticion con la misma `Idempotency-Key` aun en curso | Reintento concurrente de un POST |
| `ACC-412-001` | 412 | La cuenta cambio desde que se leyo | `If-Match` no coincide con la version actual |
| `ACC-422-001` | 422 | La cuenta esta en un estado invalido para la operacion | Regla de negocio sobre el estado |
| `ACC-422-002` | 422 | `Idempotency-Key` usada con otra peticion | Misma clave con distinto cuerpo |
| `ACC-428-001` | 428 | Falta la cabecera `If-Match` | `PUT` o `PATCH` sin precondicion |
| `ACC-429-001` | 429 | Demasiadas peticiones | Limite de tasa o de conexiones SSE superado; incluye `Retry-After` |
| `ACC-500-001` | 500 | Error inesperado | Cualquier excepcion no controlada; el detalle solo va al log |
| `ACC-503-001` | 503 | Publicador de eventos no disponible | Fallo del broker de eventos |
| `ACC-503-002` | 503 | Proveedor de credit score no disponible | Timeout, circuito abierto, bulkhead lleno o respuesta invalida |
| `ACC-503-003` | 503 | Almacen de datos no disponible | Fallo o timeout de PostgreSQL |
