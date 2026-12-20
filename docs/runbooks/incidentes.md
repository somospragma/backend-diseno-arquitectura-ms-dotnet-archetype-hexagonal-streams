# Runbook: gestion de incidentes

## Severidad

| Nivel | Criterio | Respuesta |
|---|---|---|
| SEV1 | API caida o perdida/corrupcion de datos | Inmediata, comunicacion cada 30 minutos |
| SEV2 | Degradacion (latencia, errores parciales, eventos retrasados) | En horas habiles ampliadas |
| SEV3 | Defecto menor sin impacto en clientes | Backlog normal |

## Flujo

1. **Detectar**: alarma de errores 5xx, latencia p95, `/health/ready` en 503, `accounts.events.dead_lettered` mayor que 0 o reporte de un cliente.
2. **Estabilizar primero**: mitigar (rollback, escalar, dejar sin acceso al broker) antes de investigar. Ver `rollback.md` y `dependencia-caida.md`.
3. **Investigar con las senales del servicio**:
   - Logs JSON: filtrar por `correlationId` (cabecera `X-Correlation-Id` que devuelve la API en cada respuesta y que viaja a las llamadas salientes).
   - Trazas distribuidas: `traceId` esta en cada linea de log.
   - Metricas: runtime (GC, hilos), `accounts.created`, `accounts.events.*`, `accounts.outbox.backlog`, `accounts.stream.subscribers` y `accounts.stream.dropped` (clientes SSE lentos).
4. **Comunicar**: canal del incidente, estado actual, impacto y proxima actualizacion.
5. **Cerrar**: confirmar la recuperacion con los criterios de `dependencia-caida.md`.
6. **Post-mortem sin culpables** en los 5 dias habiles siguientes: linea de tiempo, causa raiz, que detecto el problema, que lo retraso y acciones con responsable y fecha. Si hubo exposicion de datos personales, escalar a seguridad y al responsable de privacidad.

## Datos sensibles durante un incidente

No copiar tokens, cadenas de conexion ni correos completos en el canal del incidente. Los logs ya redactan los datos personales; mantener esa regla al pegar fragmentos.
