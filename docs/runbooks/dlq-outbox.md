# Runbook: eventos muertos del outbox (DLQ)

Una fila de `outbox_messages` pasa a `state = 'DeadLettered'` cuando agota `Messaging__ServiceBus__MaxAttempts` (8 por defecto, con backoff exponencial y jitter de 2 s hasta 5 min). Se incrementa la metrica `accounts.events.dead_lettered` (atributo `event.type`), que debe tener una alarma con umbral mayor que 0. La metrica `accounts.events.dispatch_failures` anticipa el problema.

La cola de Service Bus tiene ademas su propia dead-letter queue (subcola `$deadletterqueue`) para los mensajes que un consumidor no logra procesar. Este runbook cubre ambas.

## A. Filas DeadLettered en el outbox (el servicio no pudo entregar)

1. Ver la causa: `last_error` guarda el ultimo mensaje de error.

```sql
SELECT id, type, attempts, last_error, occurred_at
FROM outbox_messages
WHERE state = 'DeadLettered'
ORDER BY occurred_at;
```

2. Resolver la causa raiz (permisos de la identidad en Service Bus, cola inexistente o llena, mensaje demasiado grande, etc.; ver `dependencia-caida.md`).
3. Reprocesar: devolver la fila a `Pending`. El relay la tomara en el siguiente ciclo y el `MessageId` evita duplicados en el consumidor.

```sql
UPDATE outbox_messages
SET state = 'Pending', attempts = 0, next_attempt_at = now(), locked_until = NULL, last_error = NULL
WHERE state = 'DeadLettered' AND id IN ('<event-id-1>', '<event-id-2>');
```

4. Verificar: la fila pasa a `Dispatched` y `dispatched_at` queda informado.

## B. Mensajes en la DLQ de Service Bus (el consumidor no pudo procesar)

1. Inspeccionar los mensajes con Service Bus Explorer (Azure Portal) o `az servicebus`. `DeadLetterReason` y `DeadLetterErrorDescription` indican la causa.
2. Si el defecto esta en el consumidor, corregirlo y reenviar los mensajes desde la DLQ a la cola principal.
3. Si el mensaje es invalido para siempre (esquema desconocido), documentarlo en el incidente y descartarlo.
4. Comprobar que `schemaVersion` del mensaje es una version soportada por el consumidor (`docs/asyncapi.yaml`).

## C. Contrapresion sostenida (no es un fallo, pero conviene vigilarla)

Si `accounts.outbox.backlog` crece sin parar y no hay errores, el broker es mas lento que la tasa de eventos: el Channel acotado (`Messaging__ServiceBus__BufferCapacity`) esta lleno y el sondeo espera. Subir `BatchSize` (hasta 100) o repartir la carga entre mas replicas; cada replica reclama filas distintas gracias al lease.

## Limpieza

Las filas `Dispatched` antiguas pueden purgarse con un trabajo programado de la plataforma, por ejemplo las de mas de 30 dias:

```sql
DELETE FROM outbox_messages WHERE state = 'Dispatched' AND dispatched_at < now() - interval '30 days';
```
