# DOIFinder

Automatically extracts academic references from `.docx` documents and looks up their DOIs via the [Crossref API](https://www.crossref.org/).

## Architecture

Single ASP.NET Core web application. All logic lives in one project:

```
DOIFinder/
├── Controllers/        HTTP request handlers (Upload, Jobs, Download)
├── Models/             Data models (ProcessingJob, Reference, DoiLookupResult, JobStatus)
├── Services/           Business logic + background processing
│   ├── BackgroundWorker.cs      Hosted service — polls queue, runs jobs concurrently
│   ├── JobProcessor.cs          Processes one document end-to-end
│   ├── DocumentProcessor.cs     Reads DOCX, extracts references, writes output DOCX
│   ├── ReferenceProcessor.cs    Evaluates DOI match results
│   ├── CrossrefService.cs       Crossref API client with retry + rate-limit handling
│   ├── JobQueue.cs              File-based queue (atomic file-move claim)
│   ├── JobRepository.cs         JSON file persistence for jobs and references
│   └── FileStorage.cs           Upload / output file I/O
├── Views/
│   ├── Upload/Index.cshtml      Upload page
│   ├── Jobs/Details.cshtml      Individual job progress page
│   └── Shared/_Layout.cshtml   Common layout
├── wwwroot/
│   ├── css/site.css
│   └── js/
│       ├── upload.js            File selection, drag-drop, form submit
│       └── progress.js          Polls /api/jobs/{id}, updates progress UI
└── storage/                     Runtime data (gitignored)
    ├── uploads/                 Original DOCX files
    ├── outputs/                 Processed DOCX files
    ├── jobs/                    Job JSON metadata
    ├── references/              Extracted reference JSON
    ├── queue/pending|processing|completed
    ├── failed/
    └── temp/
```

## Setup

```bash
cd DOIFinder
dotnet restore
dotnet run
```

Open http://localhost:5000

## Configuration (`appsettings.json`)

| Key | Default | Description |
|-----|---------|-------------|
| `Storage:BasePath` | `storage` | Root storage directory |
| `WorkerSettings:MaxConcurrentJobs` | `3` | Parallel documents |
| `WorkerSettings:MaxParallelReferencesPerJob` | `5` | Parallel Crossref lookups per document |
| `Crossref:MaxRetryAttempts` | `3` | HTTP retry count |
| `Crossref:TimeoutSeconds` | `30` | Per-request timeout |

## Docker

```bash
docker build -t doifinder .
docker run -p 5000:5000 -v $(pwd)/storage:/app/storage doifinder
```
