# Arquetipo .NET 10: API hexagonal con streams (Azure)

## Descripcion

Microservicio de cuentas sobre .NET 10 (LTS) con arquitectura hexagonal y streams nativos: `IAsyncEnumerable` de punta a punta, `System.Threading.Channels` acotados (`BoundedChannelOptions`) y Server-Sent Events. Sin librerias reactivas externas. Para un CRUD clasico usar el arquetipo `dotnet-api-async`.

El servicio se despliega en Azure; este repositorio no contiene nada de despliegue (sin Bicep, Terraform ni manifiestos), solo el codigo, el `Dockerfile` y el CI de build, pruebas y seguridad.

Cuando usarlo:

- Listados o exportaciones grandes: las filas se leen y serializan en streaming con paginacion por cursor, sin cargar todo en memoria.
- Notificaciones en vivo a clientes por Server-Sent Events.
- Publicacion durable de eventos hacia Azure Service Bus sin bloquear la peticion HTTP y con contrapresion.

### Flujo de eventos

```
UseCase --(misma transaccion EF)--> accounts + outbox_messages
   |
   +--commit--> ChannelAccountEventHub --> un Channel acotado por suscriptor (DropOldest) --> SSE
   |
OutboxRelayService: sondeo del outbox --> Channel acotado (Wait = contrapresion) --> lotes a Azure Service Bus
```

SSE es en vivo y de mejor esfuerzo; Service Bus es durable (al menos una vez, con reintentos y dead letter). Ver `docs/adr/0002-azure-service-bus-y-outbox.md` y `docs/adr/0005-streams-channels-y-sse.md`. El adaptador de mensajeria es opcional: sin `Messaging__ServiceBus__QueueName` no hay outbox y los clientes SSE siguen recibiendo eventos.

## Estructura

```
src/
  domain/            Model (Accounts/AccountAggregate, SharedKernel), Ports, UseCases: sin frameworks
  infrastructure/
    driven-adapters/ Persistence (EF Core + Npgsql, outbox, idempotencia, migraciones),
                     Cache (Redis), Messaging (Service Bus + relay), EventStream (Channels),
                     CreditScore (HTTP con resiliencia); perfiles opcionales: Cosmos, Iso20022
    entry-points/    Api (Minimal APIs, Entra ID, ProblemDetails RFC 7807, SSE);
                     perfiles opcionales: Api.Bian (BIAN v14), Consumer (worker Service Bus)
    helpers/         Correlation id, cabeceras de seguridad, logs JSON, metricas, redaccion
  application/       Composition root (Program.cs, registro de adaptadores opcionales, Key Vault)
tests/
  Pragma.Accounts.Tests  Unitarias, API (WebApplicationFactory), arquitectura (ArchUnitNET),
                         contratos, Pact, integracion con contenedores (Testcontainers)
  load/                  Pruebas de carga k6 con umbrales
contracts/               Contratos oficiales fijados de los perfiles (bian/, iso20022/)
.template.config/        Plantilla `dotnet new` (parametros bian, iso20022, consumer, cosmos)
docs/                    ADRs, runbooks, contratos (OpenAPI, AsyncAPI, JSON Schema), glosario, modelo de amenazas, perfiles
scripts/                 Validacion de Conventional Commits y de cobertura del dominio
```

Dependencias hacia adentro: `domain` no referencia infraestructura, ningun adaptador referencia a otro y el entry point solo conoce puertos. Cada adaptador se puede borrar (proyecto y una linea en `ServiceRegistration`).

## Variables de entorno

.NET traduce `__` a `:` (`ConnectionStrings__Accounts` es `ConnectionStrings:Accounts`). `.env.example` y `appsettings.json` estan en paridad con esta tabla y un test falla si divergen. En Azure los secretos vienen de Key Vault (`KeyVault__Uri`), nunca de variables en claro. `appsettings.Staging.json` y `appsettings.Production.json` sobrescriben los valores por ambiente.

| Variable | Obligatoria | Valor por defecto | Descripcion |
|---|---|---|---|
| `ConnectionStrings__Accounts` | Si | - | Cadena de Azure Database for PostgreSQL. Secreto: Key Vault `ConnectionStrings--Accounts`. |
| `ConnectionStrings__Redis` | No | - | Cadena de Azure Cache for Redis. Vacia = sin cache. Secreto: `ConnectionStrings--Redis`. |
| `KeyVault__Uri` | No | - | URI del Key Vault. Si esta definida se cargan los secretos con identidad administrada. |
| `KeyVault__ReloadIntervalMinutes` | No | `5` | Cada cuantos minutos se recargan los secretos. |
| `AzureAd__Instance` | No | `https://login.microsoftonline.com/` | Autoridad de Microsoft Entra ID. |
| `AzureAd__TenantId` | Si | - | Id del tenant de Entra ID. |
| `AzureAd__ClientId` | Si | - | Id de la aplicacion (API) registrada en Entra ID. |
| `AzureAd__Audience` | No | - | Audiencia aceptada. Vacia = `api://<ClientId>`. |
| `Persistence__MaxPoolSize` | No | `50` | Maximo de conexiones del pool de Npgsql por instancia. |
| `Persistence__MinPoolSize` | No | `5` | Minimo de conexiones del pool. |
| `Persistence__ConnectionIdleLifetimeSeconds` | No | `300` | Segundos antes de cerrar una conexion ociosa del pool. |
| `Persistence__CommandTimeoutSeconds` | No | `30` | Timeout de cada comando SQL. |
| `Persistence__ConnectionTimeoutSeconds` | No | `15` | Timeout para abrir una conexion. |
| `Persistence__MaxRetryCount` | No | `3` | Reintentos de EF Core ante fallas transitorias. |
| `Persistence__AutoMigrate` | No | `False` | Aplica migraciones al arrancar. Solo Development. |
| `Cache__Ttl` | No | `00:05:00` | Vida de cada entrada de cache. |
| `Iso20022__Camt053Version` | No | `13` | Version del mensaje camt.053.001 del perfil `iso20022`: `13` (por defecto) o `08` (clientes CBPR+). Cualquier otro valor detiene el arranque. |
| `Cache__ConnectTimeoutMilliseconds` | No | `2000` | Timeout de conexion a Redis. |
| `Cache__SyncTimeoutMilliseconds` | No | `1000` | Timeout de operaciones sincronas de Redis. |
| `Cache__AsyncTimeoutMilliseconds` | No | `1000` | Timeout de operaciones asincronas de Redis. |
| `Messaging__ServiceBus__FullyQualifiedNamespace` | No | - | Namespace de Service Bus (identidad administrada). |
| `Messaging__ServiceBus__ConnectionString` | No | - | Cadena de conexion, solo para el emulador local. |
| `Messaging__ServiceBus__QueueName` | No | - | Cola de eventos. Vacia = adaptador de mensajeria desactivado (sin outbox). |
| `Messaging__ServiceBus__BufferCapacity` | No | `500` | Capacidad del Channel acotado entre el outbox y el broker (contrapresion). |
| `Messaging__ServiceBus__BatchSize` | No | `50` | Mensajes por reclamo del outbox y por envio. |
| `Messaging__ServiceBus__PollInterval` | No | `00:00:01` | Espera del sondeo cuando no hay eventos pendientes. |
| `Messaging__ServiceBus__LeaseDuration` | No | `00:01:00` | Reserva de las filas reclamadas por una instancia. |
| `Messaging__ServiceBus__MaxAttempts` | No | `8` | Intentos antes de pasar un evento a dead letter. |
| `Messaging__ServiceBus__RetryBaseDelay` | No | `00:00:02` | Base del backoff exponencial con jitter. |
| `Messaging__ServiceBus__RetryMaxDelay` | No | `00:05:00` | Tope del backoff. |
| `Messaging__ServiceBus__SendTimeout` | No | `00:00:15` | Timeout de un envio al broker. |
| `CreditScore__BaseUrl` | Si | - | URL base del proveedor de credit score. |
| `CreditScore__AttemptTimeout` | No | `00:00:03` | Timeout de cada intento HTTP. |
| `CreditScore__TotalTimeout` | No | `00:00:10` | Presupuesto total de la llamada, reintentos incluidos. |
| `CreditScore__MaxRetryAttempts` | No | `3` | Reintentos (1 a 10) con backoff exponencial y jitter. |
| `CreditScore__RetryDelay` | No | `00:00:00.500` | Base del backoff de los reintentos. |
| `CreditScore__MaxConcurrentRequests` | No | `20` | Bulkhead: llamadas concurrentes al proveedor. |
| `CreditScore__CircuitBreakSamplingDuration` | No | `00:00:30` | Ventana de muestreo del circuit breaker. |
| `CreditScore__CircuitBreakDuration` | No | `00:00:15` | Tiempo que el circuito permanece abierto. |
| `EventStream__SubscriberBufferSize` | No | `256` | Capacidad del Channel de cada suscriptor SSE (DropOldest). |
| `Cors__AllowedOrigins` | No | - | Origenes permitidos, indexados (`Cors__AllowedOrigins__0=https://app.example.com`). Un comodin impide arrancar. |
| `RateLimiting__PermitLimit` | No | `100` | Peticiones por ventana y por cliente. |
| `RateLimiting__WindowSeconds` | No | `60` | Tamano de la ventana en segundos. |
| `RateLimiting__StreamConcurrency` | No | `5` | Conexiones SSE concurrentes por cliente. |
| `OpenApi__Enabled` | No | `False` | Publica `/openapi/v1.json` y `/swagger`. |
| `ForwardedHeaders__Enabled` | No | `False` | Confia en `X-Forwarded-For/Proto` del ingress de la plataforma. |
| `FeatureManagement__AccountEventStream` | No | `True` | Feature flag del endpoint SSE. |
| `FeatureManagement__CreditScoreLookup` | No | `True` | Feature flag de la consulta de credit score. |
| `ASPNETCORE_ENVIRONMENT` | No | - | Ambiente (`Development`, `Staging`, `Production`). |
| `ASPNETCORE_HTTP_PORTS` | No | - | Puerto HTTP del contenedor (8080). |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | No | - | Activa el exportador de Azure Monitor. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | No | - | Activa el exportador OTLP. |
| `OTEL_SERVICE_NAME` | No | - | Nombre del servicio en la telemetria. |

Adicionalmente `Logging__*` y `AllowedHosts` siguen el estandar de ASP.NET Core. Toda `Options` se valida al arrancar (`ValidateOnStart`): sin la configuracion obligatoria el servicio no inicia.

## Comandos

```bash
dotnet restore Pragma.Accounts.slnx
dotnet build Pragma.Accounts.slnx -c Release                       # warnings como errores + analizadores + NuGetAudit
dotnet test --solution Pragma.Accounts.slnx -c Release --coverlet  # pruebas + gate de cobertura global (90 %)
python3 scripts/check-domain-coverage.py --threshold 90            # gate de cobertura del dominio (90 %)
dotnet format Pragma.Accounts.slnx --verify-no-changes             # estilo
dotnet tool restore && (cd tests/Pragma.Accounts.Tests && dotnet stryker)   # mutation testing del dominio (umbral 60 %)
UPDATE_CONTRACTS=1 dotnet test --solution Pragma.Accounts.slnx     # regenera OpenAPI y JSON Schema (revisar el diff)
SKIP_CONTAINER_TESTS=true dotnet test --solution Pragma.Accounts.slnx # sin Docker: omite PostgreSQL y Redis reales (Skip explicito)
k6 run -e BASE_URL=https://<ambiente-de-pruebas> -e ACCESS_TOKEN=<token> tests/load/accounts.js
docker build -t pragma-accounts-streams .
git config core.hooksPath .husky                                   # activa los hooks de Conventional Commits y ramas
```

Las pruebas de integracion usan Testcontainers (PostgreSQL 17 y Redis 7): requieren Docker. Las migraciones se aplican en las pruebas contra PostgreSQL real.

## Modelo de dominio (DDD)
Un microservicio es un bounded context: **Accounts** (`accounts`). Su unico agregado raiz es **Account**. El dominio se organiza por contexto y por agregado:
| Contexto | Agregado raiz | Operaciones (casos de uso) | Namespace |
|---|---|---|---|
| Accounts | `Account` | `CreateAccountUseCase` (abre), `GetAccountUseCase`, `ListAccountsUseCase`, `SearchAccountsUseCase`, `UpdateAccountUseCase` (reemplaza), `PatchAccountUseCase`, `DeleteAccountUseCase` (baja logica), `GetCreditScoreUseCase`, `StreamAccountEventsUseCase` | `Model.Accounts.AccountAggregate`, `Ports.Accounts`, `UseCases.Accounts` |
- **Agregado rico**: `Account` hereda de `AggregateRoot<AccountId>`, tiene constructor privado, fabricas `Open` (registra `AccountOpened`) y `Restore` (rehidrata sin eventos) y metodos de negocio (`Replace`, `Apply`, `Delete`) que registran `AccountUpdated` / `AccountDeleted`. No tiene setters publicos.
- **Eventos de dominio**: los casos de uso guardan el agregado y entregan `DequeueEvents()` al puerto `IEventPublisher` dentro de la misma unidad de trabajo (outbox). El mensaje publicado conserva el contrato de `docs/asyncapi.yaml` (`ACCOUNT_CREATED`, `ACCOUNT_UPDATED`, `ACCOUNT_DELETED`).
- **Repositorio por agregado**: `IAccountRepository` recibe y devuelve el agregado (`EfAccountRepository` en PostgreSQL, `CosmosAccountRepository` en el perfil Cosmos).
- **Shared kernel** (`Model/SharedKernel`): `AggregateRoot`, `Entity`, `IDomainEvent`, `IValueObject` y los value objects financieros `CurrencyCode` (ISO 4217), `MonetaryAmount`, `Iban` (ISO 13616) y `Bic` (ISO 9362). Las excepciones y el catalogo de errores siguen en `Model/Exceptions` y el atributo `[Sensitive]` en `Model/Sensitive`.
- Las reglas se vigilan con `DddArchitectureTests` (value objects inmutables, raices sin setters ni referencias a otras raices, repositorios solo con raices y value objects, contextos independientes, entidades internas encapsuladas). Ver `docs/adr/0008-ddd-tactico.md`.
## Perfiles opcionales
El ejemplo base usa los nombres del glosario (`Account`). Cuatro perfiles se pueden activar o borrar sin tocar el resto: **BIAN v14** (`Api.Bian`, contrato fijado en `contracts/bian`), **ISO 20022** (`Iso20022`, camt.053.001.13 por defecto y camt.053.001.08 con `Iso20022__Camt053Version=08`; XSD oficiales en `contracts/iso20022`), **consumer** (worker Service Bus) y **cosmos** (`Persistence:Provider=Cosmos`). Cada linea de composicion lleva el comentario `// profile:<nombre>`. La lista exacta de archivos, como activarlos y como borrarlos esta en `docs/profiles.md`; el detalle de BIAN en `docs/bian.md`. Con `dotnet new` se eligen al generar el proyecto: `dotnet new pragma-dotnet-streams --bian true --iso20022 false --consumer false --cosmos false`.
## Endpoints

Todos exigen un token de Microsoft Entra ID salvo `/health/*`. Base: `/api/v1/accounts`.

| Metodo | Ruta | Descripcion |
|---|---|---|
| GET | `/api/v1/accounts?limit=20&cursor=` | Listado en streaming con cursor (`items` y `nextCursor`) |
| GET | `/api/v1/accounts/events?accountId=` | Eventos en vivo (`text/event-stream`), solo de cuentas propias |
| GET | `/api/v1/accounts/{id}` | Detalle, con `ETag` |
| POST | `/api/v1/accounts` | Crear. Admite `Idempotency-Key` |
| PUT | `/api/v1/accounts/{id}` | Reemplazar. Exige `If-Match` (412 / 428) |
| PATCH | `/api/v1/accounts/{id}` | Actualizacion parcial. Exige `If-Match` |
| DELETE | `/api/v1/accounts/{id}` | Baja logica. Rol `Accounts.Admin` |
| QUERY | `/api/v1/accounts/search?limit=&cursor=` | Busqueda con cuerpo (`status`, `accountType`, `holderName`), en streaming |
| GET | `/api/v1/accounts/{id}/credit-score` | Puntaje crediticio del proveedor externo |
| GET | `/health/live`, `/health/ready` | Liveness y readiness (PostgreSQL, Redis y Service Bus si el adaptador existe) |
| GET | `/openapi/v1.json`, `/swagger` | Contrato y UI, con `OpenApi__Enabled=true` |

Errores en ProblemDetails con codigo de negocio (`docs/error-catalog.md`). El contrato versionado esta en `docs/openapi/accounts.v1.json` y los eventos en `docs/asyncapi.yaml` y `docs/schemas/account-event.v1.schema.json`.

## Seguridad

- Microsoft Entra ID (JWT Bearer) con validacion de emisor, audiencia y expiracion; deny by default; politica `AccountsAdmin` por App Role; autorizacion por objeto (propietario por claim `oid`).
- Cabeceras de seguridad (HSTS, CSP, `nosniff`, `X-Frame-Options`, `Referrer-Policy`), CORS con origenes explicitos y rate limiting nativo (429 con `Retry-After`, limite de conexiones SSE).
- Validacion de entrada con lista de caracteres permitidos y limite de cuerpo de 64 KiB.
- Datos sensibles marcados con `[Sensitive]` y enmascarados en respuestas y logs (`docs/sensitive-data-catalog.md`).
- Secretos en Azure Key Vault; `gitleaks`, `NuGetAudit`, Trivy, CodeQL y Dependabot en CI; imagen chiseled, no root, fijada por version y digest.
- Modelo de amenazas en `docs/threat-model.md`.

## Notas operativas

- Observabilidad: OpenTelemetry (trazas y metricas). Azure Monitor con `APPLICATIONINSIGHTS_CONNECTION_STRING`; OTLP con `OTEL_EXPORTER_OTLP_ENDPOINT`. Metricas de negocio en el meter `Pragma.Accounts` (`accounts.created`, `accounts.events.*`, `accounts.outbox.backlog`, `accounts.stream.*`). Logs JSON con `timestamp`, `level`, `service`, `traceId` y `correlationId`; `X-Correlation-Id` se propaga a las llamadas salientes.
- Resiliencia: timeouts por dependencia, reintentos con jitter dentro de un presupuesto total, circuit breaker y bulkhead hacia el proveedor; el outbox reintenta con backoff y deja las filas agotadas en dead letter.
- Base de datos: migraciones de EF Core versionadas (`docs/runbooks/migrations.md`), pool y timeouts configurables, baja logica y concurrencia optimista.
- Feature flags con `Microsoft.FeatureManagement` (`FeatureManagement__*`).
- Detras del ingress de la plataforma activar `ForwardedHeaders__Enabled=true` para que el rate limiting vea la direccion real del cliente.
- Runbooks: dependencia caida, dead letter del outbox, rotacion de secretos, rollback e incidentes en `docs/runbooks`.

## Documentacion

| Documento | Contenido |
|---|---|
| `docs/adr/` | Decisiones de arquitectura (hexagonal, Service Bus y outbox, Entra ID, soft delete, streams, idempotencia, configuracion) |
| `docs/runbooks/` | Operacion: dependencias, DLQ, secretos, rollback, incidentes, migraciones |
| `docs/openapi/accounts.v1.json` | Contrato REST versionado (OpenAPI 3.1) |
| `docs/asyncapi.yaml` y `docs/schemas/` | Contrato de eventos (Service Bus y SSE) |
| `docs/pacts/` | Contrato consumer-driven con el proveedor de credit score (PactNet) |
| `docs/api-compatibility.md` | Politica de compatibilidad y versionado |
| `docs/error-catalog.md` | Codigos de error estables |
| `docs/glosario.md` | Lenguaje ubicuo |
| `docs/profiles.md` y `docs/bian.md` | Perfiles opcionales (BIAN, ISO 20022, consumer, Cosmos): archivos, activacion y borrado |
| `docs/threat-model.md` | Modelo de amenazas STRIDE |
| `docs/sensitive-data-catalog.md` | Clasificacion y enmascaramiento de datos |
| `tests/load/README.md` | Pruebas de carga con umbrales |

Convenciones: Conventional Commits y ramas `<tipo>/<descripcion-en-kebab-case>` (`scripts/check-conventions.sh`, hooks en `.husky/` y workflow `conventions.yml`).
