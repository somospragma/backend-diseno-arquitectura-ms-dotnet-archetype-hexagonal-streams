# 0006. Idempotency-Key y paginacion por cursor

- Estado: Aceptado
- Contexto: los clientes reintentan `POST` cuando hay timeouts y los listados crecen sin limite.

## Decision

- `POST /api/v1/accounts` acepta la cabecera `Idempotency-Key`. El puerto `IIdempotencyStore` y su adaptador persistente (`idempotency_keys`, clave primaria `(owner_id, key)`) reservan la clave con un `INSERT` unico: de doce peticiones concurrentes con la misma clave solo una procesa. Una repeticion con el mismo cuerpo reproduce la respuesta guardada (`Idempotent-Replayed: true`); con otro cuerpo responde 422; mientras la primera sigue en curso responde 409. Las claves caducan a las 24 horas y una reserva abandonada se libera a los 2 minutos.
- Paginacion por cursor (keyset): el cursor es el ultimo `id` de la pagina anterior en base64url. Los ids son UUID v7 ordenables en el tiempo. El maximo es 100 elementos por pagina.

## Alternativas descartadas

- Guardar la respuesta en Redis: el adaptador de cache es opcional y una clave perdida permitiria duplicados.
- `OFFSET`/`LIMIT`: el costo crece con la pagina y los resultados se desplazan si hay altas durante la lectura.

## Consecuencias

- (+) Reintentos seguros y lectura de coste constante por pagina.
- (-) Hay una tabla mas que mantener; la purga de claves vencidas ocurre al reutilizar la clave y puede programarse como trabajo de plataforma.
