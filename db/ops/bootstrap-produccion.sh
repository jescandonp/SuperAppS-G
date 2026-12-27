#!/usr/bin/env bash
# Prepara una base NUEVA para produccion: migraciones + datos de referencia (roles, permisos, plantillas),
# sin empleados ni lotes de ejemplo, sin el perfil de reglas simulado y sin claves de prueba.
# Uso: db/ops/bootstrap-produccion.sh      (pide la clave del administrador; el resto de usuarios de prueba queda inactivo)
# Conexion: PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD (y PGSSLMODE=verify-full con una base administrada).
# Ejecutar UNA sola vez: volver a aplicar los seeds 001/004 reactiva a los usuarios de prueba.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
psql_bin="${PSQL:-psql}"

if "$psql_bin" -X -q -t -A -c "select 1 from schema_migrations limit 1" >/dev/null 2>&1; then
  echo "La base ya tiene migraciones aplicadas; este script es solo para una base nueva." >&2; exit 1
fi

bash "$root/apply-migrations.sh"

# Datos de referencia. Se omiten: 002 (empleados de ejemplo), 003 (lotes de importacion de ejemplo) y
# 011 (perfil de reglas simulado: decision pendiente, ver docs/runbooks/operacion-piloto.md).
for f in 001 004 005 006 007 008 009 010; do
  seed="$(ls "$root"/seeds/${f}_*.sql)"; echo "seed       $(basename "$seed")"
  "$psql_bin" -X -q -v ON_ERROR_STOP=1 -f "$seed" >/dev/null
done

# Los seeds 001 y 004 crean usuarios con claves de ejemplo: se desactivan y solo el administrador queda activo.
"$psql_bin" -X -q -v ON_ERROR_STOP=1 -c "
  update app_users set is_active = false, updated_at = now() where username in ('th.sg','gerencia.sg','operaciones.sg');
  update app_users set is_active = false, updated_at = now() where username = 'admin.sg';" >/dev/null

echo "Defina la clave del administrador (admin.sg). Hasta entonces el usuario permanece inactivo."
bash "$root/ops/set-password.sh" admin.sg
"$psql_bin" -X -q -v ON_ERROR_STOP=1 -c "update app_users set is_active = true, updated_at = now() where username = 'admin.sg'" >/dev/null
echo "Listo. admin.sg activo con la clave definida; th.sg, gerencia.sg y operaciones.sg inactivos."
