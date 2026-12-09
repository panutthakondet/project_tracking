ALTER TABLE security_monitor_sites
    ADD COLUMN IF NOT EXISTS Host varchar(1000) NULL AFTER Url;

UPDATE security_monitor_sites
SET Host = LOWER(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(TRIM(Url), LOCATE('://', TRIM(Url)) + 3), '/', 1), ':', 1))
WHERE Host IS NULL AND LOWER(TRIM(Url)) REGEXP '^https?://[^/]+';
