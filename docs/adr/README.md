# Architecture Decision Records

Las decisiones relevantes del arquetipo `dotnet-api-streams` se registran aqui en formato MADR reducido (contexto, decision, alternativas, consecuencias). Un ADR aceptado no se edita: si la decision cambia se crea otro que lo reemplaza y se marca el anterior como `Reemplazado por ADR-NNNN`.

| ADR | Titulo | Estado |
|---|---|---|
| [0001](0001-arquitectura-hexagonal.md) | Arquitectura hexagonal con adaptadores opcionales | Aceptado |
| [0002](0002-azure-service-bus-y-outbox.md) | Azure Service Bus con Transactional Outbox y Channels acotados | Aceptado |
| [0003](0003-autenticacion-microsoft-entra-id.md) | Autenticacion y autorizacion con Microsoft Entra ID | Aceptado |
| [0004](0004-soft-delete-y-concurrencia-optimista.md) | Baja logica y concurrencia optimista | Aceptado |
| [0005](0005-streams-channels-y-sse.md) | Streams de punta a punta: IAsyncEnumerable, Channels acotados y Server-Sent Events | Aceptado |
| [0006](0006-idempotencia-y-paginacion-por-cursor.md) | Idempotency-Key y paginacion por cursor | Aceptado |
| [0007](0007-configuracion-secretos-y-observabilidad.md) | Configuracion, secretos y observabilidad en Azure | Aceptado |
| [0008](0008-ddd-tactico.md) | DDD tactico: bounded context, agregado, eventos y repositorio | Aceptado |

Para crear uno nuevo: copiar el ultimo ADR, incrementar el numero, usar el nombre `NNNN-titulo-en-kebab-case.md` y agregarlo a la tabla.
