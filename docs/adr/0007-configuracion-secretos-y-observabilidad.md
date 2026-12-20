# 0007. Configuracion, secretos y observabilidad en Azure

- Estado: Aceptado
- Contexto: el servicio corre en Azure y no puede llevar secretos en archivos ni depender de un colector concreto.

## Decision

- Configuracion en capas: `appsettings.json` (sin valores peligrosos), `appsettings.{Environment}.json` (Development, Staging, Production) y variables de entorno. `localhost` solo aparece en Development.
- Secretos en Azure Key Vault (`Azure.Extensions.AspNetCore.Configuration.Secrets` con `DefaultAzureCredential`), activado solo si `KeyVault__Uri` esta definido. Los secretos se recargan cada `KeyVault__ReloadIntervalMinutes`, de modo que una rotacion no exige reinicio. Sin Key Vault se usan variables de entorno (local).
- Toda `Options` valida con `ValidateDataAnnotations().ValidateOnStart()`: un servicio sin configuracion obligatoria no arranca, y un test lo comprueba.
- Observabilidad con OpenTelemetry. El exportador de Azure Monitor se activa con `APPLICATIONINSIGHTS_CONNECTION_STRING` y OTLP con `OTEL_EXPORTER_OTLP_ENDPOINT`; ambos son opcionales. Las metricas de negocio salen del `Meter` `Pragma.Accounts`.
- Logs JSON, una linea por evento, con `timestamp`, `level`, `service`, `category`, `traceId` y `correlationId`. El dato clasificado como PII se borra con `Microsoft.Extensions.Compliance.Redaction`.
- `X-Correlation-Id` se acepta o se genera, se devuelve y se propaga a las llamadas salientes con un `DelegatingHandler`.
- Readiness con PostgreSQL, Redis y Service Bus, cada uno solo si su adaptador esta presente; liveness sin dependencias.
- Feature flags con `Microsoft.FeatureManagement` (`FeatureManagement__AccountEventStream`, `FeatureManagement__CreditScoreLookup`).

## Alternativas descartadas

- Serilog con sinks de Azure: otra dependencia para algo que el formateador JSON de la plataforma cubre.
- Secretos como variables de entorno en claro: quedan en manifiestos y en listados de procesos.

## Consecuencias

- (+) Un solo conjunto de claves (`.env.example`, README y `appsettings.json` en paridad verificada por tests).
- (-) El arranque con Key Vault necesita red y permisos `get`/`list` de secretos para la identidad administrada.
