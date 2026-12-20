# Runbook: migraciones de base de datos

El esquema de PostgreSQL se versiona con migraciones de EF Core en `src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Persistence/Migrations`. `EnsureCreated` no se usa en el servicio. Los nombres de tablas, columnas, indices y claves son explicitos y en snake_case (`ix_accounts_owner_id_id`, `pk_accounts`); un test falla si el modelo y el snapshot divergen.

## Crear una migracion

```bash
dotnet tool restore
dotnet ef migrations add <NombreEnPascalCase> \
  --project src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Persistence \
  --startup-project src/application/Pragma.Accounts.Application
```

Revisar el SQL generado (`dotnet ef migrations script`) y subir los tres archivos nuevos. Los tests `PersistenceModelTests` y `PostgresIntegrationTests` (contenedor real) validan que no queden cambios del modelo sin migrar.

## Aplicarlas en un ambiente

En Development `Persistence__AutoMigrate=true` aplica las migraciones al arrancar. En Staging y Production se genera un bundle en CI y se ejecuta como paso previo al despliegue, nunca desde varias replicas a la vez:

```bash
dotnet ef migrations bundle --self-contained -r linux-x64 \
  --project src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Persistence \
  --startup-project src/application/Pragma.Accounts.Application -o efbundle
./efbundle --connection "$ConnectionStrings__Accounts"
```

## Reglas

- Expandir y luego contraer: agregar columnas e indices en un release y quitar lo viejo en el siguiente.
- La extension `pg_trgm` (indice de busqueda por titular) la crea la migracion inicial: la identidad que migra necesita permiso para `CREATE EXTENSION` (en Azure Database for PostgreSQL debe estar permitida en `azure.extensions`).
- Revertir: ver `rollback.md`.
