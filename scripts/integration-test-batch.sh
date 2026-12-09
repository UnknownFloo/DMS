#!/usr/bin/env bash
set -euo pipefail

# End-to-end Sprint 6 check for API upload and access-log XML batch import.
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

run_id=""
sample_file="access-log-sample.xml"
input_file="batch/input/${sample_file}"
archive_dir="batch/archive"

mkdir -p batch/input batch/archive
cp "$repo_root/batch/${sample_file}" "$input_file"

docker compose up -d --build

for attempt in $(seq 1 60); do
  if [[ "$(docker compose exec -T postgres psql -U paperless -d paperless -tAc 'SELECT 1' 2>/dev/null || true)" == "1" ]]; then
    break
  fi
  if [[ "$attempt" == "60" ]]; then
    echo "PostgreSQL did not become ready." >&2
    exit 1
  fi
  sleep 2
done

# Remove legacy checked-in/fictitious rows from earlier project versions.
docker compose exec -T postgres psql -U paperless -d paperless -v ON_ERROR_STOP=1 -c \
  "DELETE FROM \"AccessLogEntries\" WHERE \"SourceFile\" LIKE 'access-log-2026-%' OR \"SourceSystem\" = 'external-audit-gateway';"

# Use the permanent sample for a deterministic rerun.
docker compose exec -T postgres psql -U paperless -d paperless -v ON_ERROR_STOP=1 -c \
  "DELETE FROM \"AccessLogEntries\" WHERE \"SourceFile\" = '${sample_file}' OR \"SourceSystem\" = 'external-access-gateway';"
cp "$repo_root/batch/${sample_file}" "$input_file"
docker compose restart batch >/dev/null

# API smoke checks follow below.

for attempt in $(seq 1 60); do
  if curl -fsS http://localhost:8080/health >/dev/null 2>&1; then
    break
  fi
  if [[ "$attempt" == "60" ]]; then
    echo "API did not become ready." >&2
    docker compose logs --no-color api >&2
    exit 1
  fi
  sleep 2
done

smoke_file="$(mktemp --suffix=.txt)"
printf 'Sprint 6 integration test document\n' > "$smoke_file"
upload_response="$(curl -fsS -F "file=@${smoke_file};type=text/plain" -F 'description=Sprint 6 integration smoke test' http://localhost:8080/api/documents/upload)"
rm -f "$smoke_file"
if ! grep -q 'Sprint 6 integration smoke test' <<<"$upload_response"; then
  echo "Document upload smoke check failed: ${upload_response}" >&2
  exit 1
fi
if ! curl -fsS http://localhost:8080/api/documents | grep -q 'Sprint 6 integration smoke test'; then
  echo "Uploaded document was not returned by the document list endpoint." >&2
  exit 1
fi

query="SELECT COUNT(*) FROM \"AccessLogEntries\" WHERE \"SourceFile\" = '${sample_file}';"
for attempt in $(seq 1 60); do
  imported="$(docker compose exec -T postgres psql -U paperless -d paperless -tAc "$query" 2>/dev/null || true)"
  if [[ "$imported" == "1" ]]; then
    break
  fi
  if [[ "$attempt" == "60" ]]; then
    echo "Expected 1 sample entry; found '${imported:-none}'." >&2
    docker compose logs --no-color batch >&2
    exit 1
  fi
  sleep 2
done

docker compose exec -T postgres psql -U paperless -d paperless -c \
  "SELECT \"SourceSystem\", \"LogTimestampUtc\", \"UserName\", \"Action\", \"Resource\", \"StatusCode\" FROM \"AccessLogEntries\" WHERE \"SourceFile\" = '${sample_file}' ORDER BY \"LogTimestampUtc\";"

docker compose exec -T batch sh -c \
  "test -z \"\$(find /app/batch/input -maxdepth 1 -name '${sample_file}' -print -quit)\" && test -n \"\$(find /app/batch/archive -maxdepth 1 -name '*${sample_file}' -print -quit)\""

echo "PASS: API document upload/list and XML batch PostgreSQL import/archiving succeeded."
