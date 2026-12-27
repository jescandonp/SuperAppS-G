#!/usr/bin/env bash
# Prueba de restauracion: restaura un .dump en una base TEMPORAL, compara conteos con la base de origen y la borra.
# Nunca toca la base de origen. Uso: db/ops/restore-test.sh <archivo.dump>
# Conexion: variables PG*; el usuario debe poder crear bases (en una base administrada, usar la base por defecto 'defaultdb' del admin).
set -euo pipefail
dump="${1:?Uso: restore-test.sh <archivo.dump>}"
src="${PGDATABASE:?Defina PGDATABASE (base de origen, solo lectura)}"
tmp="restore_test_$(date -u +%Y%m%d%H%M%S)"
admin_db="${ADMIN_DB:-postgres}"
[ -f "$dump" ] || { echo "No existe $dump" >&2; exit 2; }
[ ! -f "$dump.sha256" ] || ( cd "$(dirname "$dump")" && sha256sum -c "$(basename "$dump").sha256" )

psql -X -q -d "$admin_db" -v ON_ERROR_STOP=1 -c "create database $tmp"
trap 'psql -X -q -d "$admin_db" -c "drop database if exists $tmp" >/dev/null' EXIT
pg_restore --no-owner --no-privileges --exit-on-error -d "$tmp" "$dump"

q() { psql -X -q -t -A -d "$1" -c "$2"; }
fail=0
for t in app_users user_roles employees employee_salary_history labor_certificates employee_training_records import_batches schema_migrations; do
  a="$(q "$src" "select count(*) from $t" 2>/dev/null || echo ND)"; b="$(q "$tmp" "select count(*) from $t" 2>/dev/null || echo ND)"
  { [ "$a" = "$b" ] && [ "$a" != ND ]; } && s=OK || { s=DIFERENTE; fail=1; }
  printf '%-28s origen=%-8s restaurada=%-8s %s\n' "$t" "$a" "$b" "$s"
done
echo "Migracion mas reciente restaurada: $(q "$tmp" "select max(version) from schema_migrations")"
[ "$fail" = 0 ] && echo "RESTAURACION VERIFICADA" || { echo "ATENCION: hay diferencias (puede ser normal si la base de origen recibio cambios despues del respaldo)" >&2; exit 1; }
