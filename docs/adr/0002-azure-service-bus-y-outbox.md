# 0002. Azure Service Bus con Transactional Outbox y Channels acotados

- Estado: Aceptado
- Contexto: los eventos de cuenta deben publicarse sin perderse y sin dejar la base de datos inconsistente con lo anunciado. El servicio se despliega en Azure y usa streams (`System.Threading.Channels`) como paradigma.

## Decision

- El broker es Azure Service Bus (`Azure.Messaging.ServiceBus`). El arquetipo no tiene dependencias de AWS.
- Patron Transactional Outbox: `IEventPublisher` (`OutboxEventPublisher`) escribe el evento en la tabla `outbox_messages` con el mismo `DbContext`, dentro de la misma transaccion (`IUnitOfWork`) que el cambio de la cuenta.
- `OutboxRelayService` (BackgroundService) tiene dos etapas unidas por un `Channel` acotado (`BoundedChannelOptions`, `FullMode = Wait`):
  1. El productor reclama filas vencidas del outbox con un lease (`LeaseDuration`) y las escribe en el Channel. Si el Channel esta lleno espera: es la contrapresion hacia la base de datos.
  2. El consumidor lee el Channel por lotes (`BatchSize`) y los envia a la cola con un solo `SendMessagesAsync`.
- Reintentos con backoff exponencial y jitter (`RetryBaseDelay` hasta `RetryMaxDelay`). Tras `MaxAttempts` la fila pasa a `DeadLettered` y se atiende con el runbook `dlq-outbox`.
- Entrega al menos una vez. El `MessageId` es el id del evento: la cola con deteccion de duplicados absorbe los reenvios y los consumidores deben deduplicar por `eventId`.
- Contrato versionado: `schemaVersion` en el evento, JSON Schema en `docs/schemas` generado del codigo y verificado por un test, y `docs/asyncapi.yaml`.
- Autenticacion con identidad administrada (`DefaultAzureCredential`); la cadena de conexion existe solo para el emulador local.
- El adaptador es opcional: sin `Messaging__ServiceBus__QueueName` el outbox no se registra y entra `NoOpEventPublisher`. Los suscriptores SSE reciben el evento igualmente despues del commit a traves del hub en proceso (ADR 0005).

## Alternativas descartadas

- Publicar directamente tras el commit: un fallo del broker deja un evento perdido.
- Transacciones distribuidas entre PostgreSQL y Service Bus: no hay coordinador XA.
- MassTransit: anade una dependencia grande para un caso que cubren unas 250 lineas.
- Channel no acotado: sin contrapresion un broker lento llenaria la memoria.

## Consecuencias

- (+) Ningun evento se pierde ni se anuncia sin haberse confirmado en la base de datos.
- (+) Un broker lento frena el sondeo del outbox en vez de crecer en memoria.
- (-) Latencia del orden del intervalo de sondeo (1 s por defecto) y orden estricto no garantizado tras reintentos.
- (-) Con varias replicas dos relays no leen la misma fila mientras dure el lease, pero un lease vencido durante un envio lento puede duplicar; la deduplicacion del broker lo absorbe.
