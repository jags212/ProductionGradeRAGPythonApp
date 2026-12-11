# RAG application flow

This document describes how the Angular UI, ASP.NET Core API, background worker, OpenAI, and Qdrant work together.

> The application is a retrieval-augmented generation (RAG) pipeline, not an autonomous agent. The API retrieves relevant document chunks and gives them to the chat model as context for an answer.

## System overview

```mermaid
flowchart LR
    User[User]
    UI[Angular UI<br/>localhost:4200]
    Proxy[Angular dev proxy<br/>/api]
    API[ASP.NET Core API<br/>localhost:5000]
    Queue[Bounded in-memory job queue]
    Store[In-memory job status]
    Worker[Background worker]
    PDF[PDF extraction and chunking<br/>PdfPig]
    Embed[OpenAI embeddings<br/>text-embedding-3-large]
    Search[Qdrant collection<br/>docs, 3072 dimensions]
    Chat[OpenAI answer model<br/>gpt-4o-mini]

    User <--> UI
    UI --> Proxy --> API
    API --> Store
    API --> Queue --> Worker
    Worker --> PDF
    Worker --> Embed
    Embed --> Search
    Search --> Worker
    Worker --> Chat
    Chat --> Worker
    Worker --> Store
    Store --> API --> UI
```

In local development, Angular proxies `/api` calls to the API. OpenAI and Qdrant credentials/configuration stay on the backend; the Angular app does not receive the OpenAI API key.

## PDF ingestion flow

```mermaid
sequenceDiagram
    actor User
    participant UI as Angular UI
    participant API as ASP.NET Core API
    participant Jobs as Job store and queue
    participant Worker as Background worker
    participant PDF as PdfPig
    participant OpenAI as OpenAI embeddings API
    participant Qdrant

    User->>UI: Select a PDF and choose Index document
    UI->>API: POST /api/ingest (multipart field: file)
    API->>API: Validate extension, size (max 25 MB), and %PDF- signature
    API->>API: Save upload under backend/uploads/{jobId}.pdf
    API->>Jobs: Record queued status and enqueue ingestion job
    API-->>UI: 202 Accepted with jobId
    UI->>API: GET /api/jobs/{jobId} every 750 ms
    Worker->>PDF: Extract text from each page
    PDF-->>Worker: Page text
    Worker->>Worker: Split into character chunks (1000 chars, 200 overlap)
    Worker->>OpenAI: Embed chunks in batches of up to 64
    OpenAI-->>Worker: 3072-dimensional vectors
    Worker->>Qdrant: Ensure docs collection exists
    Worker->>Qdrant: Upsert point batches (vector + source + chunk text)
    Qdrant-->>Worker: Upsert result
    Worker->>Jobs: Mark completed with ingested chunk count
    API-->>UI: Job status and result
    UI-->>User: Show indexed chunk count
```

### Ingestion details

1. The API rejects empty files, files over 25 MB, non-PDF extensions, and files without a PDF signature.
2. The worker extracts selectable text from the PDF. Scanned/image-only pages are not OCR'd.
3. Text is split per page into chunks of up to 1000 characters with a 200-character overlap.
4. OpenAI creates embeddings using `text-embedding-3-large`.
5. Each Qdrant point stores the embedding plus `source` and `text` payload fields. Point IDs are deterministic from the source filename and chunk index.
6. The job reports the number of chunks indexed. Errors, including OpenAI quota or Qdrant errors, mark the job failed and are shown in the UI.

## Question and answer flow

```mermaid
sequenceDiagram
    actor User
    participant UI as Angular UI
    participant API as ASP.NET Core API
    participant Jobs as Job store and queue
    participant Worker as Background worker
    participant OpenAI as OpenAI API
    participant Qdrant

    User->>UI: Enter a question and context count (1–20)
    UI->>API: POST /api/query (question, topK)
    API->>API: Trim and validate question and topK
    API->>Jobs: Record queued status and enqueue query job
    API-->>UI: 202 Accepted with jobId
    UI->>API: GET /api/jobs/{jobId} every 750 ms
    Worker->>OpenAI: Embed question with text-embedding-3-large
    OpenAI-->>Worker: Query vector
    Worker->>Qdrant: Search docs for topK nearest vectors with payload
    Qdrant-->>Worker: Matching text chunks and source names
    Worker->>Worker: Build context prompt from retrieved chunks
    Worker->>OpenAI: Chat completion with gpt-4o-mini
    OpenAI-->>Worker: Answer
    Worker->>Jobs: Mark completed with answer, sources, and context count
    API-->>UI: Job status and result
    UI-->>User: Display answer, sources, and retrieved context count
```

The chat prompt instructs the model to answer using only the retrieved context. Retrieval quality depends on the PDF text, chunking, and the number of context chunks selected; this is grounding, not a guarantee against every unsupported answer.

## API endpoints

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/health` | Basic API health check |
| `POST` | `/api/ingest` | Queue PDF ingestion; multipart `file` field |
| `POST` | `/api/query` | Queue a question; JSON `question` and optional `topK` |
| `GET` | `/api/jobs/{id}` | Read queued, processing, completed, or failed job status |

Development API reference: `http://localhost:5000/swagger`. The API returns `202 Accepted` and a job ID for ingestion and query requests; the client polls the job endpoint until it completes or fails.

## Configuration and dependencies

- `OPENAI_API_KEY`: backend-only OpenAI credential. For local development, store it with .NET User Secrets.
- `Qdrant__Url`: Qdrant HTTP URL; defaults to `http://localhost:6333`.
- `QDRANT_API_KEY`: optional Qdrant API key.
- `Frontend__Origin`: allowed browser origin; defaults to `http://localhost:4200`.
- Qdrant collection: `docs`, cosine distance, 3072 vector dimensions.
- OpenAI models: `text-embedding-3-large` for document/query embeddings and `gpt-4o-mini` for answers.

See the [README](../README.md) for local startup instructions.

## Operational limits and current data note

- The queue is bounded to 100 jobs and has one worker, so work is processed sequentially.
- Queue contents and job statuses are in memory. An API restart loses pending work and job history.
- Uploaded PDFs are saved under `backend/uploads`; scanned PDFs need OCR before ingestion.
- In the current local Qdrant data, a test embedding and upsert succeeded, but reading payloads returned an LZ4 decompression error. The disposable test point was removed and the original four points were left in place. Investigate or re-index this collection before relying on its existing data; do not delete the old storage directory without a backup.
- The old `rag-qdrant` container is stopped. For new indexing, use the fresh named-volume setup in the [README](../README.md); re-upload original PDFs because the old points are not migrated.
