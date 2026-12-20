# 0008. DDD tactico: bounded context, agregado, eventos y repositorio
- Estado: Aceptado
- Contexto: el dominio tenia un agregado `Account` con value objects, pero sin bases DDD, con los eventos construidos a mano en los casos de uso y con el puerto de persistencia llamado `IAccountGateway`. Los marcos de madurez (ARQ-O-007, ARQ-O-009 a ARQ-O-018) exigen DDD tactico verificable y los perfiles BIAN e ISO 20022 necesitan value objects financieros.
## Decision
- Un microservicio es un bounded context: **Accounts**. El codigo de dominio se organiza por contexto y luego por agregado: `Model/Accounts/AccountAggregate`, `Ports/Accounts`, `UseCases/Accounts`. El namespace del agregado es `AccountAggregate` (y no `Account`) porque un namespace no puede llamarse igual que el tipo que contiene sin ambiguedad.
- `Model/SharedKernel` reune las bases (`AggregateRoot<TId>`, `Entity<TId>`, `IDomainEvent`, `IValueObject`) y los value objects financieros (`CurrencyCode`, `MonetaryAmount`, `Iban`, `Bic`). Las excepciones (`Model/Exceptions`) y `[Sensitive]` (`Model/Sensitive`) se quedan donde estaban para no romper el catalogo de errores ni el catalogo de datos sensibles.
- `Account` hereda de `AggregateRoot<AccountId>`: constructor privado, fabricas `Open` y `Restore`, metodos de negocio que registran `AccountOpened`, `AccountUpdated` y `AccountDeleted`. Sin setters publicos.
- Eventos via outbox: el caso de uso guarda el agregado y, despues de guardar con exito, entrega `DequeueEvents()` a `IEventPublisher` dentro de la misma unidad de trabajo. El mensaje publicado (`AccountEvent`) conserva los campos y los codigos `ACCOUNT_CREATED|UPDATED|DELETED` (`docs/asyncapi.yaml`). La conversion evento de dominio a mensaje vive en `AccountEvent.From`, en el modelo del contexto, y no en infraestructura, para no tocar los puertos `IEventPublisher`, `IEventBroadcaster` ni el schema; es una desviacion consciente de la especificacion.
- Un repositorio por agregado raiz: `IAccountRepository` (antes `IAccountGateway`). Las busquedas paginadas siguen en el mismo repositorio.
- Ningun agregado tiene campos cuyo tipo sea otra raiz: el credit score (servicio externo) se obtiene por un puerto de salida con el id de la cuenta.
- Reglas vigiladas por `DddArchitectureTests` (reflexion sobre los ensamblados del dominio): value objects inmutables, raices sin setters publicos y sin referencias a otras raices, repositorios que solo exponen raices, value objects, primitivos y criterios, contextos independientes y entidades internas no usadas fuera de su agregado.
- Excepcion Flat (ARQ-O-018): un CRUD de menos de tres endpoints puede usar capas planas (Controller, Service, Repository). Este arquetipo no la usa porque expone mas de tres operaciones, tiene reglas de negocio e invariantes y publica eventos.
- El ejemplo base no usa nombres BIAN. El perfil BIAN renombra contexto y agregado a `CurrentAccount` y `CurrentAccountFacility` en la plantilla `dotnet new` (ver `docs/bian.md` y `docs/profiles.md`).
## Alternativas descartadas
- Anemic domain model con la logica en los casos de uso: dispersa las invariantes y no permite registrar eventos desde el agregado.
- Publicar eventos construidos a mano en el caso de uso: duplica el conocimiento del evento y puede divergir del cambio de estado.
- Mover las excepciones al shared kernel: rompe usings y el catalogo `ACC-*` sin beneficio inmediato.
## Consecuencias
- (+) Las invariantes y los eventos viven en el agregado y se prueban sin infraestructura; las reglas DDD fallan el build.
- (+) Los value objects financieros quedan disponibles para los perfiles BIAN e ISO 20022.
- (-) Cada consumidor del dominio necesita los `using` de `Accounts`, `AccountAggregate` y `Events`.
- (-) `Replace` y `Apply` reciben la hora (`DateTimeOffset now`) para fechar el evento: el agregado no lee el reloj.
