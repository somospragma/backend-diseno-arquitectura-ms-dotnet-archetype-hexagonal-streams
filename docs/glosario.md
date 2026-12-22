# Glosario (lenguaje ubicuo)

Los terminos de esta tabla se usan tal cual en tipos, namespaces, rutas, eventos y documentacion. Si cambia un termino, se cambia aqui y en el codigo en el mismo PR.

| Termino | Definicion | Donde aparece |
|---|---|---|
| Account (cuenta) | Agregado raiz del bounded context Accounts: cuenta bancaria con titular, correo, tipo, saldo y estado. Sus invariantes viven en la propia clase y no tiene setters publicos. | `Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Account` |
| AccountId | Identificador de la cuenta (UUID v7, ordenable por tiempo). Value object. | `AccountId` |
| Email | Correo del titular. Value object validado. Dato personal (PII). | `Email` |
| HolderName (titular) | Nombre de la persona a cuyo nombre esta la cuenta. Value object con lista de caracteres permitidos. | `HolderName` |
| Money (saldo) | Importe no negativo con maximo cuatro decimales. Value object. | `Money` |
| AccountType (tipo) | Tipo de cuenta en mayusculas (por ejemplo `SAVINGS`). Value object. | `AccountType` |
| AccountStatus (estado) | `ACTIVE`, `INACTIVE` o `BLOCKED`. | `AccountStatus`, `AccountStatusNames` |
| Owner (propietario) | Identidad (claim `oid` de Microsoft Entra ID) que creo la cuenta. Define quien puede verla y modificarla. | `Account.OwnerId` |
| Caller (llamador) | Identidad autenticada que hace la peticion: `SubjectId` (oid) e `IsAdmin` (rol `Accounts.Admin`). | `CallerIdentity` |
| Administrator (administrador) | Llamador con el App Role `Accounts.Admin`. Puede leer cualquier cuenta y es el unico que puede eliminar. | `AccountsSecurity.AdminRole`, politica `AccountsAdmin` |
| Soft delete (baja logica) | Eliminar marca `DeletedAt`; la fila se conserva y deja de ser visible en toda consulta. | `Account.DeletedAt`, filtro global de EF Core |
| Revision / ETag | Token de concurrencia optimista. Se expone como `ETag` y se exige como `If-Match` en PUT y PATCH. | `Revision`, `Versioned<T>`, `ETagHeader` (no es parte del agregado) |
| Cursor | Marca opaca de paginacion por keyset: el ultimo `id` de la pagina anterior en base64url. | `PageCursor`, `AccountPageResponse.NextCursor` |
| Stream (flujo) | Secuencia que se produce y consume elemento a elemento sin materializarla: `IAsyncEnumerable` en lecturas y `Channel` en eventos. | `IAccountRepository.StreamAllAsync`, `ChannelAccountEventHub` |
| Channel acotado | `System.Threading.Channels.Channel` con capacidad fija (`BoundedChannelOptions`). El modo de llenado define la contrapresion: `Wait` (el productor espera) o `DropOldest` (se descarta lo mas viejo). | `OutboxRelayService`, `ChannelAccountEventHub` |
| Backpressure (contrapresion) | Mecanismo por el que un consumidor lento frena al productor en lugar de acumular memoria. | `OutboxRelayService.Buffer` |
| Server-Sent Events (SSE) | Respuesta `text/event-stream` por la que el servidor empuja eventos a un cliente conectado. | `GET /api/v1/accounts/events` |
| Event hub (difusor) | Componente en proceso que copia cada evento confirmado al Channel de cada suscriptor. | `ChannelAccountEventHub`, `IEventBroadcaster` |
| Domain event (evento de dominio) | Hecho ocurrido sobre una cuenta, registrado por el agregado: `AccountOpened`, `AccountUpdated`, `AccountDeleted`. Se publica como `ACCOUNT_CREATED`, `ACCOUNT_UPDATED`, `ACCOUNT_DELETED` (contrato versionado con `schemaVersion`). | `AccountDomainEvent`, `AccountEvent`, `docs/schemas` |
| Outbox | Tabla `outbox_messages` donde se guarda el evento en la misma transaccion que la cuenta. | `OutboxEventPublisher`, `EfOutboxStore` |
| Relay (despachador) | `BackgroundService` que reclama filas del outbox, las pasa por un Channel acotado y las envia a Service Bus con reintentos. | `OutboxRelayService` |
| Lease (reserva) | Reserva temporal (`locked_until`) de una fila del outbox por un relay; si el relay cae, la reserva vence y otro la toma. | `IOutboxStore.ClaimPendingAsync` |
| Dead letter (evento muerto) | Fila del outbox que agoto sus intentos (`state = DeadLettered`). Se reprocesa a mano segun el runbook. | `docs/runbooks/dlq-outbox.md` |
| Idempotency-Key | Cabecera de POST que permite reintentar una creacion sin duplicarla. | `IdempotencyEndpointFilter`, `idempotency_keys` |
| Port (puerto) | Interfaz del dominio que describe una dependencia externa (`I...Gateway`, `I...Store`, `I...Publisher`). | `Pragma.Accounts.Domain.Ports` |
| Driven adapter (adaptador de salida) | Implementacion de un puerto contra una tecnologia: PostgreSQL, Redis, Service Bus, Channels, HTTP. Opcional y borrable. | `src/infrastructure/driven-adapters` |
| Entry point (punto de entrada) | Adaptador que recibe trafico: la API REST. | `src/infrastructure/entry-points` |
| Use case (caso de uso) | Operacion de negocio que orquesta el dominio a traves de puertos. Nunca llama a otro caso de uso. | `*UseCase` |
| Credit score (puntaje crediticio) | Calificacion de una cuenta obtenida de un proveedor externo. | `CreditScore`, `ICreditScoreGateway` |
| Sensitive data (dato sensible) | Propiedad marcada con `[Sensitive]`; se enmascara en respuestas y descripciones de log. | `SensitiveAttribute`, `docs/sensitive-data-catalog.md` |
| Correlation id | Identificador `X-Correlation-Id` que viaja en logs, respuestas y llamadas salientes. | `CorrelationIdMiddleware` |
| Problem details | Formato RFC 7807 de los errores, con el codigo de negocio en `code`. | `DomainExceptionHandler`, `ErrorCatalog` |
| Bounded context Accounts | Limite del modelo del microservicio: la cuenta bancaria y sus reglas. Un micro es un contexto. | `Domain.Model.Accounts`, `Domain.Ports.Accounts`, `Domain.UseCases.Accounts` |
| AggregateRoot (raiz de agregado) | Entidad que protege las invariantes del agregado, registra eventos de dominio (`Raise`) y los entrega con `DequeueEvents()`. Solo las raices tienen repositorio. | `AggregateRoot<TId>`, `Account` |
| Entity (entidad) | Objeto con identidad: dos entidades son iguales si tienen el mismo tipo e id. | `Entity<TId>` |
| Value object | Tipo inmutable, validado al construirse y comparado por valor; implementa `IValueObject`. | `AccountId`, `Money`, `CurrencyCode`, `Iban` |
| Repository (repositorio) | Puerto de persistencia de un agregado: recibe y devuelve la raiz. | `IAccountRepository` |
| Shared kernel (nucleo compartido) | Bases DDD y value objects financieros sin dependencias, compartidos por todos los contextos. | `Domain.Model.SharedKernel` |
| CurrencyCode | Codigo de moneda ISO 4217 de una lista cerrada, con sus decimales (minor units). | `CurrencyCode` |
| MonetaryAmount | Importe no negativo con la escala de su moneda. | `MonetaryAmount` |
| Iban | Numero de cuenta bancaria internacional (ISO 13616): normalizado y con digitos de control (mod 97). | `Iban` |
| Bic | Codigo identificador de entidad (ISO 9362): 8 u 11 caracteres. | `Bic` |
| Perfil BIAN | Modulo opcional que expone las 4 operaciones del control record `CurrentAccountFacility` (BIAN v14). | `Pragma.Accounts.Infrastructure.Api.Bian`, `docs/bian.md` |
| Perfil ISO 20022 | Adaptador opcional (capa anticorrupcion) que emite el saldo como camt.053.001.13 (por defecto) o camt.053.001.08 (clientes CBPR+), segun `Iso20022:Camt053Version`. | `Pragma.Accounts.Infrastructure.Iso20022` |
