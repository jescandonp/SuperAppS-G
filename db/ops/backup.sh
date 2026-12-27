#!/usr/bin/env bash
# Respaldo logico de la base (pg_dump formato custom) y, opcionalmente, de los PDFs de certificados.
# Uso: db/ops/backup.sh <directorio-destino> [directorio-de-certificados]
# Conexion: PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD (y PGSSLMODE=verify-full con una base administrada).
set -euo pipefail
dest="${1:?Uso: backup.sh <directorio-destino> [directorio-de-certificados]}"; certs="${2:-}"
mkdir -p "$dest"; stamp="$(date -u +%Y%m%dT%H%M%SZ)"
db_file="$dest/sg_superapp-$stamp.dump"
pg_dump --format=custom --no-owner --no-privileges --file="$db_file"
echo "Base: $db_file ($(du -h "$db_file" | cut -f1))"
if [ -n "$certs" ] && [ -d "$certs" ]; then
  tar --force-local -czf "$dest/certificados-$stamp.tar.gz" -C "$certs" .
  echo "Certificados: $dest/certificados-$stamp.tar.gz"
fi
( cd "$dest" && sha256sum "sg_superapp-$stamp.dump" > "sg_superapp-$stamp.dump.sha256" )
