# Perfil BIAN v14: Current Account
Service domain (SD): `CurrentAccount`. Control record (CR) implementado: `CurrentAccountFacility`. Los business queries (BQ) no se implementan: AmountBlock, Booking, Charge, DebitandCredit, Deposit, Interest, IssuedDevice, Payment y Sweep.
Fuente fijada (no se descarga en la compilacion): repositorio `bian-official/public`, release 14.0.0, commit `d8f05a0ed600c6574f3d3bcaba031997900c03d8`, archivos y sha256 en `contracts/bian/SOURCE`. Licencia Apache-2.0.
## Operaciones
La ruta oficial se monta bajo `/bian/v14` (por ejemplo `/bian/v14/CurrentAccount/Initiate`). El test de contrato compara la parte oficial de la ruta, sin el prefijo de montaje.
| Operacion (operationId) | Metodo y ruta oficial | Caso de uso | Estado |
|---|---|---|---|
| `CurrentAccountFacility/Initiate` | `POST /CurrentAccount/Initiate` | `CreateAccountUseCase` | Implementada |
| `CurrentAccountFacility/Update` | `PUT /CurrentAccount/{currentaccountid}/Update` | `PatchAccountUseCase` (campos presentes) | Implementada |
| `CurrentAccountFacility/Control` | `PUT /CurrentAccount/{currentaccountid}/Control` | `PatchAccountUseCase` (solo `AccountStatus`) | Implementada |
| `CurrentAccountFacility/Retrieve` | `GET /CurrentAccount/{currentaccountid}/Retrieve` | `GetAccountUseCase` | Implementada |
| Operaciones de BQ (`Interest/*`, `Charge/*`, `Sweep/*`, `DebitandCredit/*`, `Payment/*`, `IssuedDevice/*`, `Booking/*`, `Deposit/*`, `AmountBlock/*`) | varias | n/a | No implementadas |
Seguridad, rate limiting, CORS, errores RFC 7807 y correlation id son los mismos del entry point REST (el modulo referencia `Pragma.Accounts.Infrastructure.Api`). El YAML oficial declara `200` para Initiate/Update/Control con la referencia a `BadRequest`: el modulo responde `200` con la representacion `RetrieveCurrentAccountFacility`.
## Campos (subconjunto con los nombres exactos del YAML)
| Campo BIAN | Dominio | Nota |
|---|---|---|
| `CurrentAccountNumber.Account` | `AccountId` | Solo en respuestas |
| `CurrentAccountNumber.Name` | `HolderName` | Requerido en Initiate |
| `CustomerReference.ItemInventoryType` | `Email` | El esquema oficial solo tiene un texto libre; el ejemplo base exige correo |
| `AccountType.Currentaccounttypevalues` | `AccountType` | `BusinessCurrentAccount`=BUSINESS, `PersonalCurrentAccount`=PERSONAL, `StandardCurrentAccount`=STANDARD, `StudentCurrentAccount`=STUDENT, `YouthCurrentAccount`=YOUTH, `JointCurrentAccount`=JOINT, `SalaryAccount`=SALARY, `IslamicCurrentAccount`=ISLAMIC, `BasicBankAccount`=BASIC, `PrivateBankingCurrentAccount`=PRIVATE_BANKING. Un tipo del dominio fuera de la lista se informa como `StandardCurrentAccount` |
| `AccountBalance.AssetHolding` + `AccountCurrency` | `Money` | El esquema oficial de `Balance` no tiene campo de importe: el ejemplo transporta el importe en `AssetHolding` (decimal con punto) y la moneda en `AccountCurrency`, que se valida (ISO 4217, escala) aunque el dominio base no la guarda; las respuestas informan `USD` |
| `AccountBalance.CreditDebitIndicator` | (fijo `CRDT`) | El saldo del dominio nunca es negativo |
| `AccountCurrency` | validacion | Usada si el saldo no trae moneda |
| `AccountStatus.Accountstatustypevalues` | `AccountStatus` | `Enabled`=ACTIVE, `Disabled`=INACTIVE, `Pending`=BLOCKED. `Deleted` y `Proforma` se rechazan (400) |
Concurrencia: `Update` y `Control` respetan `If-Match` si viene; si no, leen la revision actual (el contrato oficial no tiene cabecera de precondicion).
## Eventos
AsyncAPI 3.0 oficial: canales `CurrentAccountFacility/Created` y `CurrentAccountFacility/Updated`. El mapeo vive en `BianMapper.ToChannel`: `AccountOpened` a `CurrentAccountFacility/Created`, `AccountUpdated` a `CurrentAccountFacility/Updated` (`AccountDeleted` no tiene canal BIAN). El ejemplo no publica eventos BIAN; el test comprueba que los canales existen en el AsyncAPI oficial.
## Test de contrato
`tests/Pragma.Accounts.Tests/Profiles/Bian/BianContractTests.cs`: (1) sha256 de los dos YAML contra `SOURCE`; (2) rutas, metodos y operationId expuestos contra el YAML, sin rutas de mas; (3) cada propiedad de los DTOs existe en el esquema oficial del mismo nombre; (4) los canales mapeados existen en el AsyncAPI.
## Como actualizar la fuente
`scripts/bian-fetch.sh <commit>` descarga los dos YAML de ese commit, los guarda en `contracts/bian/` y regenera `contracts/bian/SOURCE` con los sha256. Despues ejecutar los tests: si el contrato cambio, el test de contrato indica que DTO o ruta hay que ajustar.
