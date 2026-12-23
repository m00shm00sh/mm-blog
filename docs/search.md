# Post search and embeddings

Post search uses a dedicated `post_search_documents` table with weighted full-text and pgvector columns;
`PostSearchService` runs EF Core candidate queries and fuses them with reciprocal rank fusion.

## Schema and synchronization

- Migration `0023_AddPostSearch.sql` enables `pgvector` and creates `post_search_documents`:
  - `post_id` is the primary key and cascades with the post.
  - `revision_id`, `title`, and `contents` snapshot the latest post revision.
  - `search_tsv` is a generated weighted `tsvector` (`title` weight A, `contents` weight B) with a GIN index.
  - `embedding vector(384)` stores the document embedding; `embedding_model` identifies the model that produced
    it, and `embedding_attempted_at` drives retry fairness for failed embedding attempts.
- Database triggers refresh the row whenever `posts.latest_revision_id` changes, including revision deletes.
  Existing posts are backfilled by the migration.
- Changing the latest title or body clears the embedding; an identical revision preserves it.
- Vector search currently performs an exact scan after permission filtering. Add an approximate index (and
  configure pgvector iterative scans) only when permission-safe filtering and recall have been validated.

## Hybrid query

`PostSearchService.SearchAsync` normalizes the query, optionally embeds it, and calls
`AppDbContext.SearchContentAsync`. Candidate retrieval and ranking run as two EF Core queries; the resulting
candidate lists are fused in memory with reciprocal rank fusion.

- **Access control** uses the same rules as `GetAvailableContent` through the shared
  `ResolveSearchAccess`/`WhereAccessibleBy` EF helper: the viewer's current `search` role claims
  (`ClaimsPrincipal.GetRoles(RoleNamespace.Search)`) become a tag filter in both candidate queries, and a post
  is eligible when the viewer is its author or one of its tags matches a search role. Anonymous viewers use
  the built-in `search:public` role. The predicate is applied before each branch's candidate limit so private
  posts cannot consume result slots or leak through either branch.
- **Lexical branch** uses Npgsql EF Core full-text search: `EF.Functions.WebSearchToTsQuery`, `Matches`, and
  `RankCoverDensity`.
- **Vector branch** uses `Pgvector.EntityFrameworkCore` `Vector.CosineDistance` against the mapped `vector(384)`
  property, only for documents embedded with the current generator model and within
  `Search:MaxVectorDistance`.
- **Fusion** uses reciprocal rank fusion with `Search:RrfK`, `Search:LexicalWeight`, and
  `Search:VectorWeight`. Candidate lists use a branch limit derived from the requested page size.
- If embeddings are disabled or embedding the query fails, search falls back to the lexical branch.
- `PostgresSupportExtensions.OptionsBuilder` enables pgvector type mapping with `UseVector()`; the model maps
  the `tsvector` and `vector` columns directly.

## Pagination

Search supports keyset (cursor) pagination only:

- Results are ordered by fused score descending, then post id ascending; `Next` encodes the last returned
  position as an opaque base64url token.
- `limit` defaults to the soft limit `Search:DefaultLimit` (20). Requests above `Search:MaxLimit` (100) are
  clamped to the hard limit.
- Cursors are bound to the query, embedding model/state, and search ranking configuration via a fingerprint.
  Tampered, malformed, or mismatched cursors return a bad-request failure.
- The cursor is a pagination position, not an authorization token: access control is evaluated again on every
  request.
- Pagination is bounded by the per-branch candidate window (`CandidateMultiplier`, `MinCandidateLimit`,
  `MaxCandidateLimit`). A page is returned with a next cursor only while the fused candidate set still has
  more rows; edits between pages can naturally shift ordering, as with any stateless ranked search.

## Interfaces

- JSON: `GET /api/v1/search?q=<query>&limit=<n>&from=<token>`. Accepts API-key or JWT authentication and
  allows anonymous requests. Returns `query`, ranked `results`, `vector_used`, and optional `next`; invalid
  `from` cursors or limits/query validation failures return `400`.
- HTML: `GET /search?q=<query>&limit=<n>&from=<token>`. The post layout includes a search form; results
  link to `/blog/{slug}` and expose a `Next page` link derived from the opaque cursor.
- Bulk JSON: `POST /api/v1/bulk/blog/search` accepts standard bulk items with `{ "query", "limit", "from" }`
  input and returns a search response per item. It uses the dedicated `bulk-search` item bucket and requires
  an API key with the `bulk-search` permit (having only `view-posts` is not sufficient), plus the route's
  `10` requests / `300` global per `60s` admission budget. Item admission follows the `bulk-search` bucket
  defaults (`60` per-key, `300` admin, `1500` global per `60s`).
- Both single interfaces use the shared `view-posts` rate-limit bucket and the same search-access filter as
  listing. Bulk blog listing (`POST /api/v1/bulk/blog/list`) similarly uses `bulk-listing` with defaults
  `120`/`600`/`3000` per `60s`.

## Configuration

```json
"Search": {
  "DefaultLimit": 20,
  "MaxLimit": 100,
  "RrfK": 60,
  "LexicalWeight": 1.0,
  "VectorWeight": 0.7,
  "MaxVectorDistance": 0.8,
  "Embeddings": {
    "Enabled": true,
    "Provider": "hashing",
    "Dimensions": 384,
    "MaxInputCharacters": 8000,
    "BatchSize": 16,
    "PollInterval": "00:00:15"
  }
}
```

- Embeddings are disabled by default (`Provider: "none"`), leaving lexical-only search.
- The built-in `hashing` provider is deterministic and dependency-free for development; it is selected by
  setting `Search:Embeddings:Enabled=true` and `Search:Embeddings:Provider=hashing`.
- The built-in `bge-onnx` provider runs `BAAI/bge-small-en-v1.5` on CPU via ONNX Runtime and the BERT
  WordPiece tokenizer (`Microsoft.ML.Tokenizers`). Configure `ModelPath` to the BGE `model.onnx` and
  `TokenizerPath` to `vocab.txt`; query inputs receive the model card's retrieval instruction and document
  inputs are raw title/body text. The generator truncates prompts to the model's 512-token limit and
  normalizes CLS-token embeddings for cosine similarity. The model files are not committed to the repository
  and should be provisioned as deployment assets.
  ```json
  "Embeddings": {
    "Enabled": true,
    "Provider": "bge-onnx",
    "Dimensions": 384,
    "ModelPath": "models/bge-small-en-v1.5/model.onnx",
    "TokenizerPath": "models/bge-small-en-v1.5/vocab.txt",
    "BatchSize": 16,
    "PollInterval": "00:00:15"
  }
  ```
  ```bash
  mkdir -p models/bge-small-en-v1.5
  curl -L https://huggingface.co/BAAI/bge-small-en-v1.5/resolve/main/onnx/model.onnx \
    -o models/bge-small-en-v1.5/model.onnx
  curl -L https://huggingface.co/BAAI/bge-small-en-v1.5/resolve/main/vocab.txt \
    -o models/bge-small-en-v1.5/vocab.txt
  ```
- For another semantic model, implement `IEmbeddingGenerator` and replace the `IEmbeddingGenerator` DI
  registration. The generator's `ModelId` is stored with each embedding; documents from another model are not
  used by the vector branch until re-embedded. Query/document input roles are passed as `EmbeddingInputKind`,
  so asymmetric models can apply model-specific prefixes inside the generator.
- The schema dimensions are fixed at 384 (`SearchOptions.EmbeddingDimensions`). Changing to a model with a
  different output dimension requires a migration that alters the `vector(N)` column (and will invalidate old
  embeddings).
- The hosted `PostSearchEmbeddingWorker` drains pending documents in batches and retries failed items with
  rotated attempt ordering. Updates are guarded by revision id so a concurrent edit cannot be overwritten by a
  stale embedding.
- A model-id change automatically makes existing embeddings pending for the worker (search ignores embeddings
  from other model ids until re-embedded). For a forced full rebuild—same model id changed, recovery, or
  migration—resolve `PostSearchEmbeddingRehasher` and call `RehashAllAsync`; it clears stored embedding state
  (including retry timestamps) and drains the pending queue with the configured generator. Changing the vector
  dimension still requires a schema migration because the `vector(384)` column type is fixed by migration.
