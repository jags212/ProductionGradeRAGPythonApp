# RAG PDF app

This repository now includes an Angular frontend and an ASP.NET Core API/worker for uploading PDFs and asking questions grounded in their contents. Qdrant remains the vector store, and OpenAI is used for embeddings and answer generation.

The original Python implementation remains in the root-level Python files as a reference during migration.

See [docs/rag-flow.md](docs/rag-flow.md) for the architecture diagrams and step-by-step PDF ingestion and question-answering flows.

## Requirements

- .NET 10 SDK
- Node.js 22.12 or newer and npm
- Qdrant reachable at `http://localhost:6333` (or configure `Qdrant__Url`)
- An OpenAI API key

The API uses the `docs` collection and 3,072-dimensional `text-embedding-3-large` vectors. The repository's existing `qdrant_storage` data returned LZ4 payload-decompression errors during .NET retrieval testing. Keep that folder untouched as a recovery copy; use a fresh Docker named volume and re-upload the original PDFs to rebuild a searchable collection.

## Run locally (PowerShell)

Start a fresh local Qdrant instance:

```powershell
docker run -d --name rag-qdrant-clean --restart unless-stopped `
  -p 127.0.0.1:6333:6333 -p 127.0.0.1:6334:6334 `
  -v rag-qdrant-clean-data:/qdrant/storage `
  qdrant/qdrant:v1.20.3
```

This creates an empty `docs` collection when the first PDF is ingested. Re-upload the source PDFs; this does not migrate the old points. The ports are bound to loopback because this local Qdrant instance has no API-key authentication. To start it again later, use `docker start rag-qdrant-clean`.

Start the backend:

```powershell
$env:OPENAI_API_KEY = "your-key"
dotnet run --project backend\RagApp.Api.csproj --urls http://localhost:5000
```

In another terminal, start Angular:

```powershell
Set-Location frontend
npm start
```

Open `http://localhost:4200`. The Angular development server proxies `/api` requests to the backend on port 5000.

While running in Development, open `http://localhost:5000/swagger` for the interactive API reference, or `http://localhost:5000/openapi/v1.json` for the raw OpenAPI specification. Use the UI's **Try it** controls to call the API. Ingestion and query endpoints return a job ID; use `GET /api/jobs/{id}` to poll until the job completes. Query and upload jobs call OpenAI/Qdrant, so those services must be configured for successful processing.

Optional configuration:

- `Qdrant__Url` — Qdrant HTTP endpoint; defaults to `http://localhost:6333`.
- `QDRANT_API_KEY` — Qdrant API key, when required.
- `Frontend__Origin` — allowed browser origin; defaults to `http://localhost:4200`.

## API

- `POST /api/ingest` — multipart form upload with a `file` PDF field; returns a job ID.
- `POST /api/query` — JSON body such as `{"question":"...","topK":5}`; returns a job ID.
- `GET /api/jobs/{id}` — poll queued, processing, completed, or failed job status.
- `GET /api/health` — basic API health check.

PDF extraction is text-based; scanned PDFs require OCR before they can be searched. The replacement worker uses a bounded in-process queue and keeps job status in memory, so queued/running jobs and job history do not survive an API restart. Use a durable queue and persistent job store before deploying where restart recovery is required.

New uploads use character-bounded chunks with overlap; they retain the existing embedding model and vector dimensions, but their chunk boundaries may differ from documents indexed by the legacy Python sentence splitter.
