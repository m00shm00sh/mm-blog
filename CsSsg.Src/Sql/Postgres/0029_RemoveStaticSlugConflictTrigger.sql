-- Static asset mutations are serialized in application code through per-slug advisory locks and
-- explicit upsert/rename conflict handling. Remove the UUID slug-rewrite trigger so duplicate slugs
-- surface as conflicts instead of being silently rewritten.
DROP TRIGGER IF EXISTS static_assets_resolve_slug_conflict_v2 ON static_assets;
