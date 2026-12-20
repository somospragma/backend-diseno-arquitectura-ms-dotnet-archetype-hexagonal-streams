# Modelo de amenazas (STRIDE)

Alcance: el microservicio de cuentas y sus dependencias directas (Microsoft Entra ID, Azure Database for PostgreSQL, Azure Cache for Redis, Azure Service Bus, proveedor de credit score, Azure Key Vault). El despliegue (red, WAF, API gateway) es responsabilidad de la plataforma y se documenta aparte. Este documento se revisa en cada cambio de arquitectura o de dependencia.

## Diagrama de flujo de datos

```
Cliente --HTTPS--> [Gateway/WAF] --HTTPS--> [API Accounts] --TLS--> PostgreSQL
Cliente <--SSE---- [Gateway/WAF] <--------- [API Accounts] --TLS--> Redis
                                                  |-------TLS--> Credit score (HTTP externo)
                                                  |-------AMQP-> Service Bus (relay del outbox)
                                                  |-------HTTPS> Key Vault (arranque / rotacion)
Cliente --OAuth 2.0--> Microsoft Entra ID (emite el token que la API valida)
```

Fronteras de confianza: Internet a gateway, gateway a API, API a cada servicio gestionado, API a proveedor externo.

## Amenazas y controles

| ID | STRIDE | Amenaza | Control implementado | Evidencia |
|---|---|---|---|---|
| T-01 | Spoofing | Un atacante llama a la API sin identidad o con un token falsificado. | JWT Bearer de Microsoft Entra ID con validacion de firma, emisor, audiencia y expiracion; `FallbackPolicy` deny-by-default; solo `/health/*` (y la documentacion si se habilita) es anonimo. | `SecurityApiTests` |
| T-02 | Spoofing | Reutilizar un token emitido para otra API. | Validacion de audiencia (`api://<ClientId>`); el `oid` es obligatorio para identificar al llamador. | `SecurityApiTests` |
| T-03 | Tampering | Modificar la cuenta de otro usuario cambiando el id (IDOR). | Autorizacion por objeto: el `oid` del token debe ser el `OwnerId` de la cuenta; el administrador es la unica excepcion. Una cuenta ajena responde 404. Listados y stream SSE filtrados por propietario. | `Account.IsAccessibleBy`, `SecurityApiTests`, `UseCaseTests` |
| T-04 | Tampering | Actualizaciones perdidas por escrituras concurrentes. | Concurrencia optimista: `ETag`/`If-Match`, 412 y 428. | `AccountsApiTests` |
| T-05 | Tampering | Alterar datos de entrada (inyeccion, XSS, payload gigante). | Validacion explicita por campo con lista de caracteres permitidos, consultas parametrizadas de EF Core, `LIKE` con escape, limite de body de 64 KiB. | `RequestValidator`, `AccountsApiTests`, `EfAccountRepositoryTests` |
| T-06 | Repudiation | Negar haber eliminado una cuenta. | Baja logica con `deleted_at`, evento `ACCOUNT_DELETED` y logs JSON con `correlationId` y `traceId`. Solo el administrador elimina. | `UseCaseTests`, `OutboxApiTests` |
| T-07 | Information disclosure | El correo (PII) aparece en respuestas o logs. | `[Sensitive]` aplicado por `SensitiveData`, redaccion de parametros `[PiiData]` en los logs. | `SensitiveDataTests`, `LogRedactionTests` |
| T-08 | Information disclosure | Errores con trazas o detalles internos. | Manejador global con ProblemDetails genericos y codigo de negocio; el detalle solo va al log. | `AccountsApiTests` |
| T-09 | Information disclosure | Secretos en el repositorio o en la imagen. | Key Vault con identidad administrada; sin secretos en `appsettings`; `gitleaks` en CI; `.env.example` sin valores. | `ci.yml`, `StartupWithoutConfigurationTests` |
| T-10 | Information disclosure | Cabeceras permisivas o CORS abierto. | HSTS, CSP restrictiva, `nosniff`, `X-Frame-Options`; CORS con lista explicita (un comodin impide arrancar). | `SecurityHeadersTests`, `SecurityApiTests`, `StartupWithoutConfigurationTests` |
| T-11 | Denial of service | Inundar la API o abrir miles de conexiones SSE. | Rate limiting por direccion del cliente (429 con `Retry-After`), limite de conexiones SSE concurrentes, limite de body y paginacion acotada (max 100). Cada suscriptor SSE tiene un Channel acotado: un cliente lento pierde eventos, no memoria. | `RateLimitTests`, `StreamConcurrencyTests`, `ChannelAccountEventHubTests` |
| T-12 | Denial of service | Un proveedor lento agota los hilos. | Timeouts por dependencia, bulkhead y circuit breaker en el cliente HTTP; pool de conexiones acotado en PostgreSQL; la cache nunca bloquea una operacion. | `CreditScoreResilienceTests` |
| T-13 | Denial of service | Repeticion de POST por reintentos del cliente. | `Idempotency-Key` con reserva unica en base de datos. | `IdempotencyApiTests`, `PostgresIntegrationTests` |
| T-14 | Elevation of privilege | Un usuario normal ejecuta operaciones de administrador. | Politica `AccountsAdmin` (App Role `Accounts.Admin`) en `DELETE`. | `SecurityApiTests` |
| T-15 | Elevation of privilege | Cadena de suministro: paquete o imagen comprometida. | Central Package Management con lockfiles, `NuGetAudit`, Trivy, Dependabot, SBOM, imagenes fijadas por version y digest. | `ci.yml`, `RepositoryHygieneTests` |
| T-16 | Tampering | Evento perdido o duplicado entre BD y broker. | Transactional outbox + relay con reintentos y dead letter; `MessageId` igual al id del evento para deduplicar. | `OutboxApiTests`, `OutboxRelayTests`, `PostgresIntegrationTests` |
| T-17 | Denial of service | Un broker lento llena la memoria del servicio. | El Channel entre el outbox y el broker es acotado con `FullMode = Wait`: el sondeo espera en lugar de acumular. | `OutboxRelayTests.FullChannel_AppliesBackpressureToTheProducer` |
| T-18 | Information disclosure | Un suscriptor SSE recibe eventos de cuentas ajenas. | El caso de uso filtra por propietario antes de emitir; el frame no incluye `ownerId`. | `StreamingAndPagingApiTests`, `UseCaseTests` |

## Casos de abuso considerados

1. Enumeracion de cuentas probando ids: un id ajeno responde 404 igual que uno inexistente; los ids son UUID v7 y el rate limiting acota el barrido.
2. Reintentos agresivos de un cliente con timeout corto: `Idempotency-Key` evita duplicados; el rate limiting acota el volumen.
3. Un administrador comprometido: el borrado es logico y reversible a mano desde la base de datos; todo queda auditado por correlacion y evento.
4. Replay de un evento en el consumidor: el `eventId` es unico y permite deduplicar.
5. Cliente SSE que nunca lee: su Channel descarta lo mas viejo, el contador `accounts.stream.dropped` lo hace visible y el limite de conexiones por cliente acota cuantos puede abrir.

## Riesgos residuales y pendientes de plataforma

- WAF, mTLS entre gateway y API y reglas de red privada (Private Endpoint) no estan en este repositorio.
- Los datos personales se guardan en claro en PostgreSQL (cifrado en reposo del servicio, no por columna). Si el negocio exige cifrado por columna se agrega con `ValueConverter` y clave en Key Vault.
- El proveedor de credit score no autentica la llamada de salida en este arquetipo: se anade segun el contrato del proveedor real.
- SSE no reenvia eventos perdidos durante una desconexion: quien necesite entrega garantizada debe consumir la cola de Service Bus.
