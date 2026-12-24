-- Media blob migration copies legacy media_blobs rows to S3 and repoints media_revisions.location.
-- Revision rows stay immutable except for this explicit, transaction-scoped location-only update path.

CREATE FUNCTION csssg_media_revision_location_update() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF current_setting('cs_sg.allow_media_revision_location_update', true) = 'on'
       AND new.id IS NOT DISTINCT FROM old.id
       AND new.created_at IS NOT DISTINCT FROM old.created_at
       AND new.updated_at IS NOT DISTINCT FROM old.updated_at
       AND new.content_length IS NOT DISTINCT FROM old.content_length
       AND new.content_type IS NOT DISTINCT FROM old.content_type
       AND new.author_id IS NOT DISTINCT FROM old.author_id
       AND new.media_id IS NOT DISTINCT FROM old.media_id
       AND new.rev_num IS NOT DISTINCT FROM old.rev_num
       AND new.location IS DISTINCT FROM old.location
    THEN
        RETURN new;
    END IF;

    RAISE EXCEPTION '% rows are immutable', tg_table_name
        USING ERRCODE = 'check_violation';
END;
$$;

DROP TRIGGER media_revisions_immutable_update ON media_revisions;

CREATE TRIGGER media_revisions_immutable_update
    BEFORE UPDATE ON media_revisions
    FOR EACH ROW EXECUTE FUNCTION csssg_media_revision_location_update();
