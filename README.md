# Paperless DMS

Paperless DMS is a document management system built for the SWEN3 semester project. It combines a browser interface, a REST API, PostgreSQL metadata, S3-compatible file storage, background OCR, full-text search, and optional AI-generated summaries.

## Sprint 5

Sprint 5 completes the document editing and AI-summary workflows:

- Edit existing PDF text in the browser. Scanned pages use OCR to identify editable text regions.
- Recognize and edit text in scanned images, with recognized regions highlighted in the editor.
- Save PDF and image edits as separate copies so the uploaded original stays intact.
- Run OCR and update the search index for edited copies after saving.
- Configure Gemini or an OpenAI-compatible local provider and regenerate summaries with a selected output style and optional instructions.
- Format summaries in the document overview and ignore stale search-index hits whose document records no longer exist.
- Add clear English section comments across the application source and deployment files.

## Architecture

```text
Browser ── Nginx ── Paperless API ── PostgreSQL
                         │
                         ├── Silo object storage
                         ├── RabbitMQ ── OCR worker ── Elasticsearch
                         │                    └──────── GenAI worker
                         └── Elasticsearch search
```

The OCR worker downloads uploaded files from Silo. It renders PDF pages with Ghostscript and recognizes English and German text with Tesseract. OCR results are sent to the indexer and saved with the document record. Edited copies use the same processing flow so their current text can be searched.

## Services

| Service | Purpose | Local address |
| --- | --- | --- |
| `ui` | Static frontend served by Nginx; proxies API requests | <http://localhost/> |
| `api` | ASP.NET Core REST API | <http://localhost:8080/> |
| `postgres` | Document metadata and relationships | `localhost:5432` |
| `silo` | S3-compatible file storage | <http://localhost:9000/> |
| `rabbitmq` | Background processing queues | <http://localhost:15672/> |
| `worker` | PDF/image OCR | Internal service |
| `indexer` | Writes OCR results to Elasticsearch | Internal service |
| `elasticsearch` | Full-text search index | <http://localhost:9200/> |
| `genai-worker` | Generates summaries using the configured provider | Internal service |
| `kibana` | Elasticsearch inspection | <http://localhost:5601/> |
| `logstash` | Receives application logs | `localhost:5044` |

## Run locally

### Requirements

- Docker and Docker Compose
- .NET 8 SDK for local builds

### Start the application

From the repository root:

```bash
docker compose up -d --build
docker compose ps
```

Open <http://localhost/> to upload and manage documents. The API health check is available at <http://localhost/api/health>; Swagger is available at <http://localhost:8080/swagger>.

Upload a PDF or image and wait for OCR and indexing to finish. Search by filename, description, or recognized text. Follow background processing with:

```bash
docker compose logs -f worker indexer genai-worker
```

To stop the services while preserving data:

```bash
docker compose down
```

PostgreSQL, Silo, and Elasticsearch data use named Docker volumes. `docker compose down -v` also deletes those volumes and their data.

### Build and run the .NET projects locally

```bash
dotnet restore Paperless.sln
dotnet build Paperless.sln
dotnet test Paperless.sln
```

The OCR worker requires Ghostscript and Tesseract at runtime; Docker installs them in its image.

## Document editing and storage

Editing creates a new document record and a new stored file. It does not replace the uploaded original. In Docker, files are stored in the `paperless-documents` bucket in Silo. Browser-created copies use a `kopie_XX_` filename under the original document's storage directory. The new file is sent through OCR before it appears in text search.

The PDF editor uses PDF.js to render pages, Tesseract.js for scanned pages, and PDF-Lib to create the edited PDF. The image editor highlights OCR text regions and saves a reconstructed image copy.

## AI summaries

Open **AI Settings** from the frontend to configure one provider:

- Google Gemini
- A local or remote OpenAI-compatible endpoint, such as Ollama

Summary regeneration also supports structured overview, short summary, key points, and timeline formats, with optional user instructions. Generated Markdown is escaped and formatted by the frontend before display.

## API endpoints

| Method | Endpoint | Purpose |
| --- | --- | --- |
| `GET` | `/api/documents` | List documents |
| `GET` | `/api/documents/{id}` | Read document metadata |
| `GET` | `/api/documents/{id}/file` | Open the stored file |
| `GET` | `/api/documents/search?q={query}` | Search indexed text and metadata |
| `POST` | `/api/documents/upload` | Upload a document and start OCR |
| `PUT` | `/api/documents/{id}` | Update document metadata |
| `DELETE` | `/api/documents/{id}` | Delete a document and its stored file |
| `POST` | `/api/documents/{id}/edit/pdf/upload` | Save a browser-edited PDF copy |
| `POST` | `/api/documents/{id}/edit/image` | Save an edited image copy |
| `GET`, `PUT` | `/api/genai/settings` | Read or update AI providers |
| `POST` | `/api/documents/{id}/summary/regenerate` | Queue a new summary |
| `GET`, `POST` | `/api/collections` | List or create collections |

## Repository layout

```text
frontend/                 Static pages, styles, and browser-side editors
src/Paperless.Api/        REST API, persistence, storage, search, and queues
src/Paperless.Worker/     OCR processing worker
src/Paperless.Indexer/    Elasticsearch indexing worker
src/Paperless.GenAI/      Summary generation worker
tests/                    API service tests
docker-compose.yml        Local application and infrastructure services
```

## Local development credentials

The Compose file uses development-only defaults:

- PostgreSQL: `paperless` / `paperless`
- RabbitMQ: `guest` / `guest`
- Silo: `paperless` / `paperless-secret-key`

Do not reuse these credentials outside a local development environment. No AWS account or AWS service is required; Silo provides the S3-compatible storage endpoint locally.

## Sprint 6: Scheduled access-log XML batch and integration test

The `batch` application is a standalone .NET scheduled service. It reads XML files from the host folder `batch/input` (mounted at `/app/batch/input`), stores valid entries in PostgreSQL, and moves processed files to the host folder `batch/archive`. External systems can drop matching XML files into `batch/input`. The executable end-to-end check is `scripts/integration-test-batch.sh`.

### XML format

The XML schema is `batch/access-logs.xsd`. External systems provide one or more `<entry>` elements. A neutral demonstration file is stored at `batch/access-log-sample.xml` and copied to `batch/input/access-log-sample.xml` during the integration test:

| Element | Required | Purpose |
| --- | --- | --- |
| `sourceSystem` | Yes | Identifies the external producer |
| `timestampUtc` | Yes | UTC ISO timestamp |
| `user` | Yes | Real user or service account |
| `action` | Yes | Recorded action |
| `resource` | Yes | Target resource |
| `statusCode` | Yes | HTTP status between 100 and 599 |
| `ipAddress` | No | Optional source address |

Batch configuration environment variables:

| Variable | Default | Purpose |
| --- | --- | --- |
| `BATCH_CONNECTION_STRING` | local PostgreSQL connection | PostgreSQL database |
| `BATCH_INPUT_FOLDER` | `/app/batch/input` | Directory containing input XML |
| `BATCH_ARCHIVE_FOLDER` | `/app/batch/archive` | Directory for processed files |
| `BATCH_FILENAME_PATTERN` | `access-log-*.xml` | Configurable filename pattern |
| `BATCH_XSD_PATH` | `/app/batch/access-logs.xsd` | XML schema used for format validation |
| `BATCH_SCHEDULE_TIME` | `01:00` | Daily execution time in 24-hour `HH:mm` format |
| `BATCH_RUN_ON_STARTUP` | `true` | Run once immediately when the container starts |
| `BATCH_ARCHIVE_REMOVE_SOURCE` | `true` | Move source files into archive instead of copying |

### Integration test HOWTO

From the repository root, run:

```bash
bash scripts/integration-test-batch.sh
```

The script builds and starts the Compose project, copies `batch/access-log-sample.xml` into `batch/input`, waits for PostgreSQL and the API, uploads and lists a test document through the public API, verifies that the sample produced exactly one database row, prints the row, and verifies archiving. The sample row remains available for database demonstration. It exits nonzero and prints relevant logs if a check fails. It does not delete Docker volumes or unrelated database rows.

For a manual walkthrough, inspect service status and batch logs:

```bash
docker compose ps
docker compose logs batch
```

The batch service automatically creates `AccessLogEntries`, processes `batch/input/access-log-*.xml` once at startup, and archives the files. It also automatically records real API requests as `SourceFile = 'api-live'`. Query persisted rows:

```bash
docker compose exec postgres psql -U paperless -d paperless -c 'SELECT "SourceSystem", "LogTimestampUtc", "UserName", "Action", "Resource", "StatusCode", "IpAddress", "SourceFile" FROM "AccessLogEntries" ORDER BY "LogTimestampUtc";'

docker compose exec postgres psql -U paperless -d paperless -c 'SELECT COUNT(*) AS imported_entries FROM "AccessLogEntries";'
```

Verify archiving:

```bash
docker compose exec batch sh -c 'ls -la /app/batch/input; ls -la /app/batch/archive'
```

The integration-test row count is one entry from `access-log-sample.xml`. To test another external XML file, copy it into `/app/batch/input` and restart the batch container:

```bash
docker compose restart batch
docker compose logs -f batch
```

### Ready system-status button and access-log view

Every page in the navbar has a **Ready** button. It opens a live diagnostics panel for PostgreSQL, RabbitMQ, Elasticsearch, Silo object storage, and the XML batch database table. A green result means the check succeeded; an exclamation mark includes the exact HTTP or connection error. The panel also shows the last application diagnostic entries. Use **Refresh** to run all checks again.

The XML batch card links to **Access Logs**. This read-only UI at <http://localhost/pages/access-logs.html> shows persisted `AccessLogEntries`, including timestamp, source system, user, action, resource, HTTP status, IP address, source file, and import time. Entries can be searched and filtered by status code.
