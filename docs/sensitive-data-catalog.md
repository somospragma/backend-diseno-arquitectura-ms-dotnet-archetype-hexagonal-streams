# Catalogo de datos sensibles

Cada propiedad marcada con `[Sensitive]` debe aparecer aqui (lo verifica `DocumentationParityTests.EverySensitiveProperty_IsListedInTheCatalog`). La clasificacion y la estrategia de enmascaramiento se declaran una sola vez, en el atributo del modelo de dominio; `SensitiveData` (capa Api) las aplica a las respuestas HTTP y a las descripciones de objetos para logs, y el pipeline de redaccion de `Microsoft.Extensions.Compliance.Redaction` borra los parametros de log marcados con `[PiiData]` o `[FinancialData]`.

Taxonomia: `Pii` (datos personales), `Financial` (datos financieros), `Secret` (credenciales y tokens). Estrategias: `Full` (`****`), `Email` (`a***@dominio.com`) y `LastFour` (`****1234`).

| Propiedad | Clasificacion | Estrategia | Donde se enmascara | Almacenamiento |
|---|---|---|---|---|
| `Account.HolderName` | Pii | `Full` | Logs (parametro `[PiiData]` del mensaje de auditoria); la API lo devuelve completo solo a quien puede ver la cuenta | Columna `accounts.holder_name` en PostgreSQL (cifrado en reposo del servicio gestionado) y cache Redis |
| `Account.Email` | Pii | `Email` | Respuestas HTTP (el correo completo nunca sale de la API) y descripciones de log | Columna `accounts.email` en PostgreSQL y cache Redis |
| `Account.OwnerId` | Pii | `Full` | No se incluye en respuestas ni en los frames SSE; descripciones de log | Columna `accounts.owner_id`; tambien viaja en el payload del evento hacia Service Bus |

## Reglas adicionales

- Nunca se registran cuerpos de peticion completos. Para registrar un objeto se usa `SensitiveData.Describe(obj)`, que enmascara cada propiedad `[Sensitive]`.
- Los parametros de `LoggerMessage` con datos personales llevan `[PiiData]`; el redactor los borra antes de llegar a cualquier destino (`LogRedactionTests`).
- Las cadenas de conexion y claves viven en Azure Key Vault, no en archivos de configuracion.
- Agregar un campo sensible: marcarlo con `[Sensitive]`, anadirlo a esta tabla y cubrirlo con un test de enmascaramiento.
