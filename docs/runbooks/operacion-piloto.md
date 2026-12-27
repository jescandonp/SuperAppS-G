# Runbook de operación: piloto S&G Super App

Estado: borrador de la Fase 3. Los procedimientos con scripts (`db/ops/`, `db/apply-migrations.sh`) se probaron contra un PostgreSQL 18 local. **Nada se probó todavía en un servidor real**: lo que dependa del proveedor está marcado como *verificar*.

## 1. Contexto y decisiones

| Tema | Decisión |
|---|---|
| Presupuesto | USD 25–45 al mes |
| Acceso | Zero Trust o VPN; la aplicación no se publica en internet abierto |
| Operación | La opera el equipo de desarrollo |
| Proveedor a evaluar primero | DigitalOcean (verificar plan de PostgreSQL administrado y bloqueo del puerto 25); Vultr de respaldo |
| Residencia de datos | Sin exigencia de centro de datos en Bogotá para el piloto |

Antes de cargar datos reales de empleados falta: contrato de tratamiento de datos (DPA) con el proveedor y una prueba de restauración exitosa (sección 5).

## 2. Arquitectura

```
usuario ── VPN / Zero Trust ──> Caddy (TLS, frontend estático, /api) ──> API .NET 10 ──> PostgreSQL administrado
                                                                          └─ volumen de PDFs de certificados
```

- `deploy/docker-compose.yml`: `caddy` y `api`. La API no publica puertos. El perfil `local` agrega un PostgreSQL de pruebas y **no se usa en producción**.
- Caddy escucha en `BIND_ADDRESS` (por defecto `127.0.0.1`). Con VPN, la IP privada de esa red; el cortafuegos del servidor bloquea todo lo demás.
- Frontend y API se sirven bajo el mismo dominio: la cookie de sesión es `SameSite=Strict`.

## 3. Secretos y configuración

- Todo va en `deploy/.env` (no se versiona; plantilla en `deploy/.env.example`). Permisos `600`, propietario el usuario que ejecuta Docker.
- La clave de la base viaja solo en `POSTGRES_CONNECTION` (`ConnectionStrings__Postgres`), con `SSL Mode=VerifyFull` en una base administrada. Una clave larga generada, no escrita a mano.
- `SECURE_CONFIG=true` en producción. Con eso la API se niega a arrancar si la clave de la base es `change_me`, si `admin.sg` conserva `Admin123` o si CORS apunta a localhost.
- Guardar una copia de `.env` en el gestor de claves del equipo. Sin esa copia, perder el servidor implica rehacer todas las claves.

## 4. Puesta en marcha inicial

Requisitos: cuenta en el proveedor (la crea una persona con autoridad de pago, no el asistente), dominio, VPN/Zero Trust elegido, `psql` y `docker compose` en el servidor.

1. Crear la base PostgreSQL administrada y un usuario de aplicación (no el administrador de la base). Anotar host, puerto y CA del proveedor.
2. Preparar `deploy/.env` desde la plantilla.
3. Inicializar la base, **una sola vez**:
   ```bash
   export PGHOST=... PGPORT=... PGDATABASE=sg_superapp PGUSER=sg_app PGSSLMODE=verify-full
   read -rs PGPASSWORD; export PGPASSWORD
   db/ops/bootstrap-produccion.sh
   ```
   Aplica las migraciones y los datos de referencia (roles, permisos, plantillas de turno), deja inactivos a `th.sg`, `gerencia.sg` y `operaciones.sg`, y pide la clave de `admin.sg`.
   - Deliberadamente **no** aplica `seeds/002` ni `003` (empleados y lotes de ejemplo) ni `seeds/011` (perfil de reglas simulado). **Decisión pendiente:** confirmar si el módulo de programación necesita un perfil de reglas activo para arrancar el piloto y, de ser así, cargar el real, no el simulado.
   - No volver a aplicar los seeds `001` y `004` en producción: reactivan a los usuarios de prueba.
4. Levantar: `cd deploy && docker compose up -d --build`.
5. Comprobar: `https://<dominio>/api/health`, login de `admin.sg` y que un usuario de prueba (`th.sg`) sea rechazado.
6. Crear los usuarios reales del piloto y asignarles rol (hoy no hay pantalla de administración de usuarios: se hace con SQL; pendiente de definir quién y cómo).
7. Copiar los PDFs de certificados existentes al volumen `certificates` si se migra desde el piloto local (la API busca por nombre de archivo en `SG_CERTIFICATES_PDF_DIR`).

## 5. Respaldos y prueba de restauración

Qué hay que respaldar:

| Dato | Cómo | Frecuencia |
|---|---|---|
| Base de datos | Respaldos automáticos del proveedor (*verificar* retención, y si permiten restauración a un punto en el tiempo) **más** un `pg_dump` propio guardado fuera del proveedor | Diario el del proveedor; semanal el propio |
| PDFs de certificados | Volumen `certificates` | Junto con el `pg_dump` |
| `deploy/.env` | Gestor de claves del equipo | Cada cambio |

Respaldo propio:

```bash
db/ops/backup.sh /ruta/respaldos /var/lib/docker/volumes/sg-superapp_certificates/_data
```

Genera `sg_superapp-<fecha>.dump`, su `.sha256` y un `certificados-<fecha>.tar.gz`. Guardar fuera del servidor y fuera de la cuenta del proveedor, cifrado (los certificados contienen datos personales).

**Prueba de restauración** (obligatoria antes de cargar datos reales y luego cada mes):

```bash
db/ops/restore-test.sh /ruta/respaldos/sg_superapp-<fecha>.dump
```

Verifica el checksum, restaura en una base temporal, compara conteos de tablas clave con el origen, imprime la migración más reciente y borra la temporal. Sale con error si el archivo fue alterado o si falta una tabla. Si el origen recibió cambios después del respaldo, la diferencia es esperable: repetir con un respaldo recién tomado. En una base administrada, el usuario debe poder crear bases (si no, usar un servidor de pruebas con la misma versión).

**Restauración real** (base dañada o borrada): crear una base vacía, `pg_restore --no-owner --no-privileges -d <base> <archivo.dump>`, apuntar `POSTGRES_CONNECTION` a ella, `docker compose up -d api`, extraer el `.tar.gz` de certificados en el volumen y comprobar el login. Anotar la hora y el origen del respaldo usado: los datos posteriores se perdieron.

## 6. Actualizaciones

Migraciones de base (siempre antes de actualizar la API, y solo hacia adelante):

```bash
db/apply-migrations.sh --status     # pendientes
db/ops/backup.sh /ruta/respaldos    # respaldo previo, siempre
db/apply-migrations.sh              # aplica
```

Si una migración aplicada cambió de contenido, el script se detiene: no se edita una migración aplicada, se agrega una nueva.

Aplicación:

```bash
git pull
cd deploy && docker compose up -d --build
curl -fsS https://<dominio>/api/health
```

Reversa: volver a la imagen anterior (`git checkout <etiqueta>` y `docker compose up -d --build`). Las migraciones no tienen reversa automática: si una migración nueva falla a medias, restaurar el respaldo previo.

Imágenes base (`dotnet/aspnet:10.0`, `caddy:2`, `postgres`): reconstruir con `--pull` al menos cada mes para recibir parches de seguridad. *Pendiente:* decidir si se fijan por versión o por digest.

## 7. Claves y accesos

Cambiar la clave de un usuario (cierra todas sus sesiones abiertas; la clave se pide por terminal, nunca por argumento):

```bash
db/ops/set-password.sh <usuario>
```

Mínimo 12 caracteres. Rotar `admin.sg` al desplegar y cada vez que alguien con acceso se retire del equipo.

Desactivar a un usuario que ya no debe entrar:

```sql
update app_users set is_active = false, updated_at = now() where username = '<usuario>';
update app_sessions set revoked_at = now()
 where user_id = (select id from app_users where username = '<usuario>') and revoked_at is null;
```

Rotar la clave de la base: crearla nueva en el proveedor, actualizar `deploy/.env`, `docker compose up -d api`, y revocar la anterior.

La sesión dura 30 minutos y el login se bloquea tras 5 fallos por usuario (20 por IP) durante 15 minutos.

## 8. Monitoreo mínimo

Hoy no hay monitoreo automático. Mientras no se monte, el operador revisa a diario:

- `curl -fsS https://<dominio>/api/health`
- `docker compose ps` y `docker compose logs --since 24h api | grep -E "fail|Login rechazado|bloqueado"`
- Espacio en disco del servidor y del volumen de certificados.

*Pendiente:* alerta externa de disponibilidad (un chequeo gratuito de `/api/health` que avise por correo) y alerta de espacio.

## 9. Incidentes

Clasificar al recibir el aviso y registrar hora, quién lo reportó y qué se hizo.

| Situación | Primeras acciones |
|---|---|
| La aplicación no responde | `docker compose ps`; `docker compose logs --tail 100 api caddy`; reiniciar con `docker compose up -d`. Si la API aborta al arrancar con `Arranque cancelado`, leer el motivo: es la guardia de configuración, no un fallo |
| Login falla con 503 | La API no ve la base: revisar estado y red de PostgreSQL y `POSTGRES_CONNECTION` |
| Base dañada o borrada | Sección 5, restauración real. Avisar a S&G de la ventana de datos perdida |
| Sospecha de acceso no autorizado | 1) Desactivar el usuario y cerrar sus sesiones (sección 7). 2) Rotar `admin.sg` y la clave de la base. 3) Conservar los registros (`docker compose logs` a un archivo) antes de reiniciar nada. 4) Avisar a S&G |
| Fuga o pérdida de datos personales | Conservar evidencias, contener (cortar acceso o apagar Caddy), avisar a S&G **el mismo día**. Los plazos de reporte a la autoridad de protección de datos (SIC) y el procedimiento los define S&G con su asesoría legal: *verificar* antes de producción y anotarlos aquí |
| Certificado TLS vencido o sin renovar | Revisar `docker compose logs caddy`; Caddy renueva solo si el dominio resuelve y el desafío de validación puede completarse (con VPN solo, puede requerir validación por DNS: *verificar* al elegir la herramienta) |

Después de cada incidente: causa raíz, qué se cambió para que no se repita y, si afecta a este documento, actualizarlo.

## 10. Contactos y responsables

*Por completar antes de producción:* responsable técnico y suplente, contacto de S&G para incidentes, soporte del proveedor, quién autoriza accesos nuevos.

## 11. Lista previa a datos reales

- [ ] DPA firmado con el proveedor
- [ ] Prueba de restauración exitosa, con fecha y respaldo usado
- [ ] `admin.sg` con clave nueva; `th.sg`, `gerencia.sg` y `operaciones.sg` inactivos
- [ ] `SECURE_CONFIG=true` y la API arranca
- [ ] Acceso solo por VPN/Zero Trust; los puertos 80/443 no responden desde internet abierto
- [ ] Respaldos fuera del servidor, cifrados
- [ ] Alerta de disponibilidad activa
- [ ] Decisión sobre el perfil de reglas de programación (sección 4)
- [ ] Contactos de la sección 10 completos
