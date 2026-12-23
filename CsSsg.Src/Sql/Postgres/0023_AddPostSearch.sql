-- Hybrid post search: a per-post document maintained from the latest revision, with a weighted tsvector
-- for lexical search and a pgvector embedding for semantic search.
--
-- Vector dimension is fixed by the migration; changing the embedding model dimension requires a new migration.
CREATE EXTENSION IF NOT EXISTS vector;

CREATE TABLE post_search_documents (
    post_id UUID PRIMARY KEY REFERENCES posts(id) ON DELETE CASCADE,
    revision_id UUID NOT NULL REFERENCES post_revisions(id) ON DELETE CASCADE,
    title VARCHAR(250) NOT NULL,
    contents TEXT NOT NULL,
    search_tsv TSVECTOR GENERATED ALWAYS AS (
        setweight(to_tsvector('english', coalesce(title, '')), 'A') ||
        setweight(to_tsvector('english', coalesce(contents, '')), 'B')
    ) STORED,
    embedding vector(384),
    embedding_model VARCHAR(128),
    embedded_at TIMESTAMP,
    embedding_attempted_at TIMESTAMP,
    updated_at TIMESTAMP NOT NULL DEFAULT now()
);

-- Backfill existing latest revisions before adding indexes.
INSERT INTO post_search_documents (post_id, revision_id, title, contents)
SELECT p.id, r.id, r.display_title, r.contents
FROM posts p
JOIN post_revisions r ON r.id = p.latest_revision_id;

CREATE INDEX post_search_documents_tsv_idx
    ON post_search_documents USING GIN (search_tsv);

-- Permission filters are applied in the same query, so vector search intentionally stays exact for now.
-- Add an HNSW index with iterative scan settings once the corpus is large enough to need approximation.
CREATE FUNCTION csssg_sync_post_search_document() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_rev post_revisions%ROWTYPE;
BEGIN
    IF NEW.latest_revision_id IS NULL THEN
        DELETE FROM post_search_documents WHERE post_id = NEW.id;
        RETURN NULL;
    END IF;

    SELECT * INTO v_rev
    FROM post_revisions
    WHERE id = NEW.latest_revision_id;
    IF NOT FOUND THEN
        RETURN NULL;
    END IF;

    INSERT INTO post_search_documents (post_id, revision_id, title, contents)
    VALUES (NEW.id, v_rev.id, v_rev.display_title, v_rev.contents)
    ON CONFLICT (post_id) DO UPDATE SET
        revision_id = EXCLUDED.revision_id,
        title = EXCLUDED.title,
        contents = EXCLUDED.contents,
        updated_at = now(),
        embedding = CASE
            WHEN post_search_documents.title = EXCLUDED.title
             AND post_search_documents.contents = EXCLUDED.contents
            THEN post_search_documents.embedding
            ELSE NULL END,
        embedding_model = CASE
            WHEN post_search_documents.title = EXCLUDED.title
             AND post_search_documents.contents = EXCLUDED.contents
            THEN post_search_documents.embedding_model
            ELSE NULL END,
        embedded_at = CASE
            WHEN post_search_documents.title = EXCLUDED.title
             AND post_search_documents.contents = EXCLUDED.contents
            THEN post_search_documents.embedded_at
            ELSE NULL END,
        embedding_attempted_at = CASE
            WHEN post_search_documents.title = EXCLUDED.title
             AND post_search_documents.contents = EXCLUDED.contents
            THEN post_search_documents.embedding_attempted_at
            ELSE NULL END;
    RETURN NULL;
END;
$$;

CREATE TRIGGER posts_sync_search_document
    AFTER UPDATE OF latest_revision_id ON posts
    FOR EACH ROW EXECUTE FUNCTION csssg_sync_post_search_document();
