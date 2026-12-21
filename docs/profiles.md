# Perfiles opcionales
El ejemplo base usa los nombres del glosario (`Accounts`, `Account`) y no depende de ningun perfil. Los perfiles son modulos aislados que se activan o se borran sin tocar el resto. Cada linea de composicion de un perfil lleva el comentario `// profile:<nombre>` y esta rodeada de `//#if (<nombre>)` ... `//#endif`: en el repositorio esos marcadores son comentarios (todo compila) y la plantilla `dotnet new` los usa para quitar el perfil.
| Perfil | Parametro de plantilla | Estado por defecto en el arquetipo | Borrable |
|---|---|---|---|
| BIAN v14 (Current Account) | `bian` | Presente, expuesto bajo `/bian/v14` | Si |
| ISO 20022 (camt.053.001.13 por defecto, camt.053.001.08) | `iso20022` | Presente, registrado en DI | Si |
| Consumer (worker Service Bus) | `consumer` | Presente, inactivo (`Consumer:Enabled=false`) | Si |
| Cosmos DB | `cosmos` | Presente, inactivo (`Persistence:Provider=Postgres`) | Si |
La plantilla (`.template.config/template.json`) crea el proyecto con los cuatro parametros en `false`. Para empaquetarla: `dotnet pack Pragma.Archetypes.Templates.csproj`; para probarla: `dotnet new install ./` y `dotnet new pragma-dotnet-streams -n Mi.Servicio --bian true`.
## Perfil BIAN v14
Archivos y proyectos:
- `src/infrastructure/entry-points/Pragma.Accounts.Infrastructure.Api.Bian/` (proyecto, en `Pragma.Accounts.slnx`): `BianContracts.cs`, `BianMapper.cs`, `BianCurrentAccountEndpoints.cs`.
- `contracts/bian/` (`CurrentAccount.yaml`, `asyncapi/CurrentAccount.yaml`, `SOURCE`) y `scripts/bian-fetch.sh`.
- `tests/Pragma.Accounts.Tests/Profiles/Bian/` (contrato, mapper y endpoints) y el paquete `YamlDotNet` en el proyecto de tests.
- `docs/bian.md`.
- Composicion: `Program.cs` (`using` y `app.MapBianCurrentAccountEndpoints()`) y la referencia de proyecto de `Pragma.Accounts.Application.csproj`, todo marcado `profile:bian`.
Activar: ya esta activo en el repositorio. Quitar: borrar los archivos de la lista, la referencia de proyecto y de test, el `YamlDotNet` del csproj de tests y las lineas `profile:bian`. Las rutas de BIAN no aparecen en `docs/openapi/accounts.v1.json` (grupo `ExcludeFromDescription`).
Mapa de renombre a nombres BIAN (`--bian true` en la plantilla): `Accounts` pasa a `CurrentAccount` (contexto) y `Account` a `CurrentAccountFacility` (agregado):
| Base | BIAN |
|---|---|
| `AccountAggregate` | `CurrentAccountFacilityAggregate` |
| `Model.Accounts`, `Ports.Accounts`, `UseCases.Accounts` (contexto) | `Model.CurrentAccount`, `Ports.CurrentAccount`, `UseCases.CurrentAccount` |
| `AccountOpened`, `AccountUpdated`, `AccountDeleted` | `CurrentAccountFacilityInitiated`, `CurrentAccountFacilityUpdated`, `CurrentAccountFacilityDeleted` |
| `IAccountRepository` | `ICurrentAccountFacilityRepository` |
| `CreateAccountUseCase` | `InitiateCurrentAccountFacilityUseCase` |
| `UpdateAccountUseCase` (PUT completo) | `ReplaceCurrentAccountFacilityUseCase` |
| `PatchAccountUseCase` (Update y Control de BIAN) | `UpdateCurrentAccountFacilityUseCase` |
| `GetAccountUseCase` | `RetrieveCurrentAccountFacilityUseCase` |
Limitaciones del renombre por plantilla: `dotnet new` reemplaza texto, no simbolos. Solo se reemplazan los tokens distintivos de la tabla; no se renombran el tipo `Account` ni `AccountId`/`AccountStatus` (son subcadenas de decenas de identificadores como `AccountResponse` o `AccountsDbContext`), la tabla `accounts` (no hay migracion), las rutas `/api/v1/accounts`, el contrato REST, los codigos de evento `ACCOUNT_*` ni los nombres de proyecto `Pragma.Accounts.*`. Tras generar con `--bian true` hay que revisar el diff y compilar; la parte que la plantilla no puede renombrar sin romper el contrato queda con los nombres base y se documenta en `docs/bian.md`.
La salida de la plantilla no incluye los `packages.lock.json` (dependen de los perfiles elegidos): en el proyecto generado hay que ejecutar `dotnet restore` una vez y confirmar los lockfiles antes de activar `CI=true` (restore en modo bloqueado).
## Perfil ISO 20022
- `src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Iso20022/` (proyecto): `Camt053Schema.cs`, `Camt053Mapper.cs`, `Camt053XsdValidator.cs`, `Iso20022Options.cs`, `Iso20022BalanceStatementGateway.cs`.
- Dominio: `Model/Accounts/BalanceStatement.cs` (value object) y `Ports/Accounts/IBalanceStatementGateway.cs`.
- `contracts/iso20022/` (`README.md`, `SOURCE` con los sha256, `camt.053.001.13.xsd` y `camt.053.001.08.xsd`, versionados).
- `tests/Pragma.Accounts.Tests/Profiles/Iso20022/`.
- Composicion: `ServiceRegistration.cs` (`AddIso20022BalanceStatements(configuration)`) y la referencia de proyecto, marcadas `profile:iso20022`.
Version: `Iso20022:Camt053Version` (`Iso20022__Camt053Version`) = `13` (camt.053.001.13, por defecto) o `08` (camt.053.001.08, clientes CBPR+). Se valida al arrancar (`ValidateDataAnnotations` + `ValidateOnStart`): cualquier otro valor impide iniciar la aplicacion. Un solo `Camt053Mapper` parametrizado por `Camt053Schema` (namespace `urn:iso:std:iso:20022:tech:xsd:camt.053.001.<ver>`); los campos del subconjunto son estructuralmente iguales en las dos versiones, solo cambia el namespace.
Mensaje: camt.053.001.xx (BankToCustomerStatement) saliente con `GrpHdr/MsgId`, `GrpHdr/CreDtTm`, `Stmt/Id`, `Stmt/Acct/Id/IBAN`, `Stmt/Bal/Tp/CdOrPrtry/Cd=CLBD`, `Stmt/Bal/Amt@Ccy`, `Stmt/Bal/CdtDbtInd` y `Stmt/Bal/Dt/Dt`. Obligatorios segun el XSD: `GrpHdr(MsgId, CreDtTm)`, `Stmt(Id, Acct, Bal+)`, `Bal(Tp, Amt, CdtDbtInd, Dt)`; en v13 `Stmt/Acct/Id` es opcional pero se sigue emitiendo. Etapa 1: LINQ to XML sobre ese subconjunto. Etapa 2: generar clases desde el XSD con XmlSchemaClassGenerator y reemplazar `Camt053Mapper`.
XSD oficiales versionados: `contracts/iso20022/camt.053.001.13.xsd` y `camt.053.001.08.xsd`, con su sha256 en `contracts/iso20022/SOURCE`. `Camt053XsdValidator` carga el XSD de la version configurada (ruta resuelta con `RepoPaths`). Los tests validan el XML generado contra las dos versiones, rechazan un mensaje sin `MsgId`, una moneda invalida y el namespace de la otra version, y comprueban el checksum. Los tests XSD se omiten solo si el archivo falta (`XSD oficial no presente`); nunca pasan en falso. Para actualizar un XSD: `contracts/iso20022/README.md`.
Quitar: borrar los archivos de la lista, la referencia de proyecto y de test y las lineas `profile:iso20022`.
## Perfil consumer (worker Service Bus)
- `src/infrastructure/entry-points/Pragma.Accounts.Infrastructure.Consumer/` (proyecto): `ConsumerOptions.cs`, `AccountEventMessageProcessor.cs`, `ServiceBusConsumerService.cs`, `IdempotencyProcessedMessageStore.cs`.
- Dominio: `UseCases/Accounts/HandleAccountEventUseCase.cs`, `Ports/Accounts/IProcessedMessageStore.cs`, `Ports/Accounts/IAccountEventProjection.cs`, `Model/Accounts/MessageReservation.cs`.
- `tests/Pragma.Accounts.Tests/Profiles/Consumer/`.
- Composicion: `ServiceRegistration.cs` (`AddAccountEventConsumer(configuration)`) y la referencia de proyecto, marcadas `profile:consumer`.
Se activa con `Consumer__Enabled=true`, `Consumer__QueueName` y `Consumer__FullyQualifiedNamespace` (identidad administrada) o `Consumer__ConnectionString` (emulador). Comportamiento: deduplicacion por `MessageId` (reutiliza el store de idempotencia, sin tabla nueva), complete solo tras procesar, abandon hasta `Consumer__MaxDeliveryCount` y dead-letter explicito para mensajes invalidos o que agotan entregas, fallo aislado por mensaje, correlation id desde la propiedad `correlationId`, metrica `accounts.consumer.messages`. El `ServiceBusClient` del consumer se registra con clave (`account-event-consumer`) para no reemplazar el del relay del outbox.
## Perfil Cosmos DB
- `src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Cosmos/` (proyecto): `CosmosAccountRepository.cs`, `CosmosAccountDocumentStore.cs`, `CosmosQueryBuilder.cs`, `CosmosDocuments.cs`, `CosmosPersistence.cs`.
- `tests/Pragma.Accounts.Tests/Profiles/Cosmos/` y el paquete `Microsoft.Azure.Cosmos`.
- Composicion: `ServiceRegistration.cs` (`AddCosmosPersistence()`) y la referencia de proyecto, marcadas `profile:cosmos`.
Se activa con `Persistence__Provider=Cosmos`, `Persistence__Cosmos__AccountEndpoint` (Entra ID con `DefaultAzureCredential`), `Persistence__Cosmos__DatabaseName` y `Persistence__Cosmos__ContainerName` (por defecto `accounts`, clave de particion `/id`). Concurrencia optimista con la version del dominio y `_etag` (`IfMatchEtag`), baja logica con filtro en la consulta y paginacion por keyset (`c.id > @after`, el mismo cursor opaco de la API: los continuation tokens no se exponen).
Limitaciones con Cosmos (brecha MSG-BP-005): no hay outbox transaccional (los eventos solo llegan a los suscriptores SSE; el relay a Service Bus no se registra) y la idempotencia de POST es en memoria por instancia. La alternativa de produccion es un contenedor de Cosmos con TTL para idempotencia y el change feed para publicar eventos. Las pruebas usan un doble del contenedor, no el emulador.
