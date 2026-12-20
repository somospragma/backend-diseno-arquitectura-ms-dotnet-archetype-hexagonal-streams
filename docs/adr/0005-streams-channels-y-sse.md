# 0005. Streams de punta a punta: IAsyncEnumerable, Channels acotados y Server-Sent Events

- Estado: Aceptado
- Contexto: este arquetipo existe para listados grandes sin cargar todo en memoria, notificaciones en vivo y publicacion de eventos sin bloquear la peticion. Debe conservar estos tres rasgos aunque se agreguen outbox y Service Bus.

## Decision

- Lecturas en streaming: los puertos devuelven `IAsyncEnumerable<Account>` (`AsAsyncEnumerable` de EF Core). La API serializa `Items` fila a fila; `nextCursor` se calcula al terminar de escribir los items.
- Paginacion por cursor (keyset por `id`): la pagina de `limit` filas (maximo 100) se lee con un solo `SELECT` ordenado, sin `OFFSET`.
- Eventos en vivo: `ChannelAccountEventHub` da a cada suscriptor su propio `Channel` acotado con `BoundedChannelFullMode.DropOldest`. El publicador nunca espera: un cliente lento pierde eventos (contados en `accounts.stream.dropped`) en vez de frenar a los demas. El endpoint `GET /api/v1/accounts/events` responde `text/event-stream` con `TypedResults.ServerSentEvents`.
- Entrega durable: `OutboxRelayService` conecta el outbox con Service Bus por un `Channel` acotado con `FullMode = Wait` (ADR 0002). Todos los canales usan `BoundedChannelOptions`; no existen `Channel.CreateUnbounded` (lo verifica `RepositoryHygieneTests.BoundedChannels_AreUsedForTheStreamingPaths`).
- Los hilos nunca se bloquean: `BannedSymbols.txt` y los analizadores `VSTHRD`/`CA1849` prohiben `.Result`, `.Wait()` y `GetAwaiter().GetResult()` y los convierten en error de compilacion.
- Limites: `RateLimiting__StreamConcurrency` acota las conexiones SSE por direccion del cliente y el hub emite metricas de suscriptores activos.
- Dos canales con garantias distintas: SSE es mejor esfuerzo y en vivo; Service Bus es durable. Un cliente que necesite no perder eventos debe consumir la cola o consultar la API tras reconectar.

## Alternativas descartadas

- SignalR/WebSockets: mas pesado y bidireccional cuando solo se necesita servidor a cliente.
- Un solo Channel compartido por todos los suscriptores: un lector lento bloquearia a los demas.
- Channels no acotados: sin limite de memoria.

## Consecuencias

- (+) Memoria acotada por diseno en lecturas, difusion y envio al broker.
- (-) SSE no reenvia lo perdido durante una desconexion (no hay `Last-Event-ID`): se documenta en el contrato AsyncAPI.
