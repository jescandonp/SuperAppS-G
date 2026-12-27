#!/usr/bin/env bash
# Cambia la clave de un usuario del portal y cierra todas sus sesiones abiertas.
# Uso: db/ops/set-password.sh <usuario>      (la clave se pide por terminal o por stdin; nunca por argumento)
# Conexion: variables estandar de libpq (PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD).
set -euo pipefail
user="${1:?Uso: set-password.sh <usuario>}"
case "$user" in *[!A-Za-z0-9._-]*) echo "Usuario invalido." >&2; exit 2 ;; esac
psql_bin="${PSQL:-psql}"

if [ -t 0 ]; then
  read -rsp "Nueva clave para $user (min. 12 caracteres): " pw; echo
  read -rsp "Repita la clave: " pw2; echo
  [ "$pw" = "$pw2" ] || { echo "Las claves no coinciden." >&2; exit 1; }
else
  IFS= read -r pw
fi
[ "${#pw}" -ge 12 ] || { echo "La clave debe tener al menos 12 caracteres." >&2; exit 1; }
case "$pw" in change_me|Admin123|Th123456|Gerencia123|Operaciones123) echo "Clave de ejemplo no permitida." >&2; exit 1 ;; esac

# La clave viaja por stdin (no por argv, para que no aparezca en la lista de procesos).
esc="${pw//\'/\'\'}"
n=$("$psql_bin" -X -q -t -A -v ON_ERROR_STOP=1 <<SQL
set standard_conforming_strings = on;
with u as (
  update app_users
     set password_hash = crypt('$esc', gen_salt('bf', 12)),
         password_changed_at = now(), updated_at = now()
   where username = '$user'
  returning id),
s as (
  update app_sessions set revoked_at = now()
   where user_id in (select id from u) and revoked_at is null)
select count(*) from u;
SQL
)
[ "$n" = "1" ] && echo "Clave actualizada y sesiones de $user cerradas." || { echo "Usuario '$user' no existe." >&2; exit 1; }
