-- Static assets stored in object storage with immutable, revision-tracked blobs.
-- Static assets are publicly readable and admin-content managed; they have no tag ACLs.

CREATE TABLE static_assets (
    id UUID PRIMARY KEY DEFAULT uuidv7() NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT now(),
    updated_at TIMESTAMP NOT NULL DEFAULT now(),
    slug VARCHAR(245) NOT NULL UNIQUE,
    author_id UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    pver INTEGER NOT NULL DEFAULT 1,
    latest_revision_id UUID DEFAULT NULL,
    latest_revision_author_id UUID DEFAULT NULL REFERENCES users(id) ON DELETE SET NULL,
    num_revs INTEGER NOT NULL DEFAULT 1 CHECK (num_revs > 0)
);

CREATE TABLE static_revisions (
    id UUID PRIMARY KEY DEFAULT uuidv7() NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT now(),
    updated_at TIMESTAMP NOT NULL DEFAULT now(),
    content_length INT NOT NULL CHECK (content_length >= 0),
    content_type VARCHAR(255) NOT NULL,
    author_id UUID REFERENCES users(id) ON DELETE SET NULL,
    asset_id UUID NOT NULL REFERENCES static_assets(id) ON DELETE CASCADE,
    rev_num INTEGER NOT NULL DEFAULT 1 CHECK (rev_num > 0),
    location VARCHAR(255) NOT NULL,
    UNIQUE (asset_id, rev_num)
);

ALTER TABLE static_assets ADD CONSTRAINT static_assets_latest_revision_id_fkey
    FOREIGN KEY (latest_revision_id) REFERENCES static_revisions (id)
    DEFERRABLE INITIALLY DEFERRED;

CREATE INDEX static_revisions_asset_id ON static_revisions(asset_id);
CREATE INDEX static_revisions_location ON static_revisions(location);

CREATE TRIGGER static_assets_set_timestamp BEFORE UPDATE ON static_assets
    FOR EACH ROW EXECUTE PROCEDURE set_timestamp();

CREATE TRIGGER static_revisions_set_timestamp BEFORE UPDATE ON static_revisions
    FOR EACH ROW EXECUTE PROCEDURE set_timestamp();

-- Slug duplicates are resolved by the shared conflict trigger, preserving the filename extension.
CREATE TRIGGER static_assets_resolve_slug_conflict_v2
    BEFORE INSERT OR UPDATE OF slug ON static_assets
    FOR EACH ROW EXECUTE FUNCTION csssg_resolve_slug_conflict_v2(245, true);

CREATE FUNCTION csssg_static_asset_slug_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF new.slug IS DISTINCT FROM old.slug THEN
        new.pver := old.pver + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE TRIGGER static_assets_slug_pver
    BEFORE UPDATE OF slug ON static_assets
    FOR EACH ROW EXECUTE FUNCTION csssg_static_asset_slug_pver();

CREATE FUNCTION csssg_static_asset_author_pver() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF new.author_id IS DISTINCT FROM old.author_id THEN
        new.pver := old.pver + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE TRIGGER static_assets_author_pver
    BEFORE UPDATE OF author_id ON static_assets
    FOR EACH ROW EXECUTE FUNCTION csssg_static_asset_author_pver();

CREATE FUNCTION csssg_static_revision_before_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    v_num_revs integer;
BEGIN
    SELECT num_revs INTO v_num_revs
    FROM static_assets
    WHERE id = new.asset_id
    FOR UPDATE;

    IF v_num_revs = 1
       AND NOT EXISTS (SELECT 1 FROM static_revisions WHERE asset_id = new.asset_id) THEN
        new.rev_num := 1;
    ELSE
        new.rev_num := v_num_revs + 1;
    END IF;
    RETURN new;
END;
$$;

CREATE FUNCTION csssg_static_revision_after_insert() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE static_assets
    SET num_revs = new.rev_num,
        latest_revision_id = new.id,
        latest_revision_author_id = new.author_id,
        pver = pver + 1
    WHERE id = new.asset_id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION csssg_static_revision_after_delete() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    UPDATE static_assets a
    SET latest_revision_id = (SELECT r.id
                              FROM static_revisions r
                              WHERE r.asset_id = old.asset_id
                              ORDER BY r.rev_num DESC
                              LIMIT 1),
        latest_revision_author_id = (SELECT r.author_id
                                     FROM static_revisions r
                                     WHERE r.asset_id = old.asset_id
                                     ORDER BY r.rev_num DESC
                                     LIMIT 1),
        pver = pver + 1
    WHERE a.id = old.asset_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER static_revisions_before_insert
    BEFORE INSERT ON static_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_static_revision_before_insert();

CREATE TRIGGER static_revisions_after_insert
    AFTER INSERT ON static_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_static_revision_after_insert();

CREATE TRIGGER static_revisions_after_delete
    AFTER DELETE ON static_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_static_revision_after_delete();

CREATE TRIGGER static_revisions_immutable_update
    BEFORE UPDATE ON static_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();
