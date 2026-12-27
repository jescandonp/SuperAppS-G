# Base de datos I1

Este directorio contiene la base versionada para el portal base de la S&G Super App.

## Estructura

- `bootstrap/`: scripts administrativos para crear rol, base y prerequisitos locales.
- `migrations/`: esquema transaccional versionado del incremento.
- `seeds/`: datos controlados de arranque para desarrollo.

## Flujo local propuesto

1. Crear rol y base:

```powershell
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -U postgres -f 'db/bootstrap/001_create_sg_superapp_dev.sql'
```

Nota: el script usa `\gexec` para crear la base solo si no existe. Debe ejecutarse con `psql`, no copiando el SQL manualmente dentro de otro cliente.

2. Aplicar esquema:

```powershell
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -U sg_app -d sg_superapp_dev -f 'db/migrations/001_identity_and_access.sql'
```

3. Aplicar seeds:

```powershell
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -U sg_app -d sg_superapp_dev -f 'db/seeds/001_roles_and_permissions.sql'
```

## Wrapper PowerShell

Tambien puede ejecutarse el flujo completo con:

```powershell
.\scripts\dev\Init-SgSuperAppDb.ps1
```

Si `postgres` requiere password:

```powershell
.\scripts\dev\Init-SgSuperAppDb.ps1 -PostgresPassword '<password-postgres>'
```

## Alcance I1

La base inicial cubre:

- usuarios internos;
- roles fijos del MVP;
- permisos por modulo/accion;
- notificaciones shell;
- auditoria minima.

No cubre todavia maestros funcionales de I2+.

## Seed funcional I1

Los seeds dejan preparado:

- usuario `admin.sg`
- contrasena inicial `Admin123`
- rol `ADMIN`
- notificaciones shell de arranque

## Aplicar migraciones con control de versiones (Linux, servidor y contenedor)

`db/apply-migrations.sh` aplica `db/migrations/*.sql` en orden y registra cada una en la tabla `schema_migrations`
(version, archivo, checksum, fecha). Solo necesita `psql` y las variables estandar `PGHOST`, `PGPORT`, `PGDATABASE`,
`PGUSER` y `PGPASSWORD`.

```bash
db/apply-migrations.sh                 # aplica las pendientes
db/apply-migrations.sh --status        # aplicadas y pendientes, sin cambiar nada
db/apply-migrations.sh --baseline 012  # base creada a mano: registra 001..012 sin ejecutarlas
db/apply-migrations.sh --seeds         # ademas aplica db/seeds (SOLO desarrollo)
```

- Una migracion ya aplicada se omite; si su contenido cambio despues, el script se detiene con error. Nunca se edita
  una migracion aplicada: se agrega una nueva con el siguiente numero.
- Cada migracion corre junto con su registro en una sola transaccion (si el archivo trae su propio `BEGIN/COMMIT`, se
  ejecuta tal cual y el registro se escribe despues).
- **Los seeds no se aplican en produccion**: crean `admin.sg` con la clave `Admin123` y otros usuarios de prueba.
  En un despliegue real los usuarios y claves se crean aparte.
- Para una base que ya existia (desarrollo o piloto local), ejecute una vez `--baseline <ultima migracion aplicada>`.
