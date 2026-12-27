#!/usr/bin/env bash
# Aplica db/migrations/*.sql en orden y registra cada una en schema_migrations (version, checksum, fecha).
# Una migracion ya aplicada se omite; si su contenido cambio despues de aplicarse, el script se detiene.
# Cada archivo corre en una sola transaccion junto con su registro: o queda completo o no queda nada.
#
# Conexion: variables estandar de libpq (PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD).
#
# Uso:
#   db/apply-migrations.sh                 aplica las migraciones pendientes
#   db/apply-migrations.sh --status        lista aplicadas y pendientes, sin cambiar nada
#   db/apply-migrations.sh --baseline 012  base ya creada a mano: marca 001..012 como aplicadas sin ejecutarlas
#   db/apply-migrations.sh --seeds         ademas aplica db/seeds (SOLO desarrollo: trae usuarios y claves de prueba)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
psql_bin="${PSQL:-psql}"
mode="apply"; baseline=""; seeds=0

while [ $# -gt 0 ]; do
  case "$1" in
    --status) mode="status" ;;
    --baseline) baseline="${2:?--baseline necesita el numero de la ultima migracion ya aplicada, p. ej. 012}"; shift ;;
    --seeds) seeds=1 ;;
    -h|--help) sed -n '2,15p' "$0"; exit 0 ;;
    *) echo "Opcion desconocida: $1" >&2; exit 2 ;;
  esac
  shift
done

# client_min_messages=warning: sin el ruido de los NOTICE "ya existe, se omite" de las migraciones idempotentes.
export PGOPTIONS="${PGOPTIONS:-} -c client_min_messages=warning"
q() { "$psql_bin" -X -q -v ON_ERROR_STOP=1 -t -A "$@"; }
# Se normaliza CRLF para que el checksum no dependa de como Git entrego el archivo.
checksum() { tr -d '\r' < "$1" | sha256sum | cut -d' ' -f1; }

q -c "create table if not exists schema_migrations (
        version     text primary key,
        filename    text not null,
        checksum    text not null,
        applied_at  timestamptz not null default now(),
        applied_by  text not null default current_user)" >/dev/null

pending=0
for file in "$root"/migrations/*.sql; do
  name="$(basename "$file")"; version="${name%%_*}"; sum="$(checksum "$file")"
  recorded="$(q -c "select checksum from schema_migrations where version = '$version'")"

  if [ -n "$recorded" ]; then
    if [ "$recorded" != "$sum" ]; then
      echo "ERROR: $name cambio despues de aplicarse (checksum distinto). No se edita una migracion aplicada: cree una nueva." >&2
      exit 1
    fi
    [ "$mode" = status ] && echo "aplicada   $name"
    continue
  fi

  if [ -n "$baseline" ] && [ "$((10#$version))" -le "$((10#$baseline))" ]; then
    echo "baseline   $name (se registra sin ejecutar)"
    q -c "insert into schema_migrations (version, filename, checksum) values ('$version', '$name', '$sum')" >/dev/null
    continue
  fi

  pending=$((pending + 1))
  if [ "$mode" = status ]; then echo "PENDIENTE  $name"; continue; fi

  echo "aplicando  $name"
  record="insert into schema_migrations (version, filename, checksum) values ('$version', '$name', '$sum')"
  if grep -qiE '^[[:space:]]*begin[[:space:]]*;' "$file"; then
    # La migracion maneja su propia transaccion (BEGIN/COMMIT): envolverla dejaria avisos y no sumaria atomicidad.
    q -f "$file" >/dev/null
    q -c "$record" >/dev/null
  else
    q --single-transaction -f "$file" -c "$record" >/dev/null
  fi
done

if [ "$seeds" = 1 ] && [ "$mode" = apply ]; then
  echo "AVISO: los seeds crean usuarios de prueba (admin.sg/Admin123...). No usar contra una base real."
  for file in "$root"/seeds/*.sql; do echo "seed       $(basename "$file")"; q -f "$file" >/dev/null; done
fi

[ "$mode" = status ] && echo "$pending pendiente(s)" || echo "Listo: $pending migracion(es) aplicada(s)."
