-- Per-user usage aggregation groups posts and media by their current author.
CREATE INDEX posts_author_id ON posts (author_id);
CREATE INDEX media_author_id ON media (author_id);
