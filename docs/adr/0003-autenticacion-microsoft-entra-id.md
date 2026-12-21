# 0003. Autenticacion y autorizacion con Microsoft Entra ID

- Estado: Aceptado
- Contexto: la API debe negar por defecto, identificar al llamador y evitar que un usuario lea o modifique cuentas ajenas (IDOR).

## Decision

- JWT Bearer con `Microsoft.Identity.Web` contra Microsoft Entra ID. Se validan firma, emisor, audiencia (`api://<ClientId>` por defecto) y expiracion.
- Deny by default: `FallbackPolicy` con `RequireAuthenticatedUser`. Solo `/health/*` y, si `OpenApi__Enabled=true`, `/openapi` y `/swagger` son anonimos.
- Autorizacion por funcion: la politica `AccountsAdmin` exige el App Role `Accounts.Admin` (claim `roles`). `DELETE` la usa.
- Autorizacion por objeto (anti-IDOR): el `oid` del token se compara con `Account.OwnerId`; un administrador esta exento. Una cuenta ajena responde 404 como si no existiera, para no revelar su existencia. Los listados se filtran por propietario y el stream SSE solo entrega eventos propios.
- CORS con lista explicita de origenes (`Cors__AllowedOrigins`); un comodin hace fallar el arranque. Rate limiting nativo por direccion del cliente, 429 con `Retry-After` y limite de conexiones SSE concurrentes.
- En las pruebas un `AuthenticationHandler` de prueba reemplaza al esquema JWT y no se usa nada de produccion.

## Alternativas descartadas

- Validar el token a mano con `System.IdentityModel.Tokens.Jwt`: reimplementa lo que ya cubre Microsoft.Identity.Web, incluida la rotacion de claves.
- Responder 403 en cuentas ajenas: confirma que el id existe.

## Consecuencias

- (+) Un endpoint nuevo queda protegido sin hacer nada; hacerlo publico exige `AllowAnonymous` explicito.
- (-) El servicio depende de la disponibilidad de los metadatos OpenID de Entra ID al arrancar (se cachean).
