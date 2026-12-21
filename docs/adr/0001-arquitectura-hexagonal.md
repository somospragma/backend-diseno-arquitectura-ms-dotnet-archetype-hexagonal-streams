# 0001. Arquitectura hexagonal con adaptadores opcionales

- Estado: Aceptado
- Contexto: el servicio de cuentas debe poder cambiar de base de datos, cache o broker sin tocar la logica de negocio, y cada integracion debe poder quitarse sin romper el resto.

## Decision

- Tres capas: `domain` (Model, Ports, UseCases), `infrastructure` (driven-adapters, entry-points, helpers) y `application` (composition root).
- Las dependencias van hacia adentro: `domain` solo referencia la BCL. Los puertos son interfaces con prefijo `I` (`IAccountRepository`, `IUnitOfWork`, `IEventPublisher`, `IIdempotencyStore`).
- Un caso de uso nunca llama a otro caso de uso. Los DTOs son `record`.
- Cada adaptador es un proyecto propio y opcional: Persistence (PostgreSQL), Cache (Redis), Messaging (Service Bus), EventStream (Channels), CreditScore (HTTP). Ningun adaptador referencia a otro y el entry point (`Api`) solo conoce puertos.
- `Pragma.Accounts.Application` es el unico proyecto que conoce todos los adaptadores. Redis y Service Bus se registran solo si su configuracion existe; en su lugar entra un puerto nulo (`NoCacheGateway`, `NoOpEventPublisher`).
- Las reglas se verifican con ArchUnitNET (`ArchitectureTests`): dominio sin infraestructura, adaptadores sin dependencias entre si, nombres por rol y casos de uso sin dependencias entre ellos.

## Alternativas descartadas

- Capas clasicas Controller-Service-Repository: acopla la logica a EF Core y dificulta borrar adaptadores.
- Un solo proyecto con carpetas: las dependencias solo se podrian vigilar por convencion.

## Consecuencias

- (+) El dominio se prueba sin infraestructura y los adaptadores se reemplazan o se eliminan borrando un proyecto y una linea de registro.
- (-) Mas proyectos y mas codigo de mapeo entre entidades de persistencia y modelo de dominio.
