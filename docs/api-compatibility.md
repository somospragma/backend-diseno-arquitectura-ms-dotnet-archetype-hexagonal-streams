# Politica de compatibilidad de la API

## Version y contrato

- La version mayor va en la ruta: `/api/v1/...`. El contrato vigente es `docs/openapi/accounts.v1.json` (OpenAPI 3.1), generado por el codigo con `Microsoft.AspNetCore.OpenApi`.
- El contrato esta versionado en el repositorio. El test `PlatformApiTests.OpenApiDocument_MatchesTheCommittedContract` falla si el codigo genera algo distinto de lo commiteado.
- La documentacion interactiva (`/swagger`) y el documento (`/openapi/v1.json`) se activan con `OpenApi__Enabled=true` (apagados por defecto; encendidos en Development y Staging).
- El metodo `QUERY` (busqueda con cuerpo, `/api/v1/accounts/search`) no existe en OpenAPI 3.1, por lo que no aparece en el documento generado. Se describe en el README y en `docs/error-catalog.md`; su contrato de entrada es `AccountSearchRequest` y el de salida es el mismo `AccountPageResponse` del listado.
- Los eventos tienen su propio contrato: `docs/asyncapi.yaml` y `docs/schemas/account-event.v1.schema.json`.

## Cambios compatibles (permitidos en `v1`)

- Agregar endpoints, campos opcionales en respuestas o parametros de consulta opcionales.
- Endurecer rendimiento, subir limites de tasa por encima del uso real o cambiar el texto de `detail`.

## Cambios incompatibles (exigen `v2`)

- Quitar o renombrar rutas, campos o codigos de error (`code`).
- Cambiar el tipo, el formato o la obligatoriedad de un campo existente, o los valores de `status`.
- Cambiar el significado de un codigo HTTP o de un codigo de negocio.

## Proceso para cambiar el contrato

1. Cambiar el codigo.
2. Regenerar: `UPDATE_CONTRACTS=1 dotnet test --solution Pragma.Accounts.slnx` (reescribe `docs/openapi/accounts.v1.json` y `docs/schemas/account-event.v1.schema.json`).
3. Revisar el diff del contrato en el PR. Un diff que quite o estreche algo es un cambio incompatible y requiere nueva version.
4. Si el cambio es incompatible: nueva ruta `/api/v2`, `v1` se mantiene al menos 6 meses y se anuncia con las cabeceras `Deprecation` y `Sunset` (RFC 8594).

## Eventos

Los eventos llevan `schemaVersion` (entero) y un esquema JSON por version mayor. Agregar campos opcionales no cambia la version; cualquier otro cambio crea `account-event.v2.schema.json` y `v1` se sigue publicando hasta que los consumidores migren. Los frames de Server-Sent Events son un subconjunto del evento (sin `ownerId`).

## Concurrencia, reintentos y streams

- `PUT` y `PATCH` exigen `If-Match` con el `ETag` recibido (412 si esta desactualizado, 428 si falta).
- `POST` admite `Idempotency-Key` para reintentos seguros.
- Los listados devuelven `items` y `nextCursor`; el cursor es opaco y no se debe construir en el cliente. `GET /api/v1/accounts/events` es `text/event-stream` y no garantiza entrega ante desconexiones (ver ADR 0005).
