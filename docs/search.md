# Post search and embeddings

Post search is implemented in the database layer as a hybrid ranking query over a dedicated
`post_search_documents` table.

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
`AppDbContext.SearchContentAsync`.

- **Access control** uses the same rules as post listing: a post is eligible when the viewer is its author or
  owns a `search` role matching one of its tags. Anonymous viewers have the built-in `search:public` role.
- **Lexical branch** uses `websearch_to_tsquery('english', query)` and `ts_rank_cd`.
- **Vector branch** uses cosine distance (`<=>`) only for documents embedded with the current generator model
  and within `Search:MaxVectorDistance`.
- **Fusion** uses reciprocal rank fusion with `Search:RrfK`, `Search:LexicalWeight`, and
  `Search:VectorWeight`. Candidate lists use a larger branch limit derived from the requested limit/offset.
- If embeddings are disabled or embedding the query fails, search falls back to the lexical branch.

## Configuration

```json
"Search": {
  "DefaultLimit": 10,
  "MaxLimit": 50,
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
- For a semantic model, implement `IEmbeddingGenerator` and replace the `IEmbeddingGenerator` DI registration.
  The generator's `ModelId` is stored with each embedding; documents from another model are not used by the
  vector branch until re-embedded.
- The schema dimensions are fixed at 384 (`SearchOptions.EmbeddingDimensions`). Changing to a model with a
  different output dimension requires a migration that alters the `vector(N)` column (and will invalidate old
  embeddings).
- The hosted `PostSearchEmbeddingWorker` drains pending documents in batches and retries failed items with
  rotated attempt ordering. Updates are guarded by revision id so a concurrent edit cannot be overwritten by a
  stale embedding.
