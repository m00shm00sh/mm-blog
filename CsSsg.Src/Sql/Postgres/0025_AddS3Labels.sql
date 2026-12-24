-- Non-sensitive locator metadata for each S3 media storage instance label.
--
-- Locations stored in media_revisions/inflight_blobs encode the label and blob UUID
-- (s3:<label>:<uuid>). A label permanently maps to (region, bucket) for real AWS S3, or
-- (service_url, bucket) for Garage/testing mocks and other S3-compatible endpoints. Exactly one of region or
-- service_url is set, and together with the bucket and UUID it universally locates the object.
-- Credentials are configuration/secrets-only and are never stored here.
CREATE TABLE s3_labels (
    -- labels are expected to stay short (~32 chars); 64 leaves reasonable headroom
    label VARCHAR(64) PRIMARY KEY,
    region VARCHAR(64),
    bucket VARCHAR(255) NOT NULL CHECK (length(bucket) > 0),
    service_url VARCHAR(512),
    CONSTRAINT s3_labels_region_or_service_url
        CHECK ((region IS NOT NULL) <> (service_url IS NOT NULL)),
    CONSTRAINT s3_labels_region_not_blank
        CHECK (region IS NULL OR length(region) > 0),
    CONSTRAINT s3_labels_service_url_not_blank
        CHECK (service_url IS NULL OR length(btrim(service_url)) > 0)
);

-- A label is a permanent binding to one storage locator. Changing region/service_url/bucket requires a new
-- label rather than silently repointing historical media locations.
CREATE TRIGGER s3_labels_immutable_update
    BEFORE UPDATE ON s3_labels
    FOR EACH ROW EXECUTE FUNCTION csssg_reject_update();
