-- Object-key prefix is part of the durable label locator. Existing labels use the media/ prefix by default.
ALTER TABLE s3_labels
    ADD COLUMN prefix VARCHAR(255) NOT NULL DEFAULT 'media';
