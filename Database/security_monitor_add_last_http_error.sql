ALTER TABLE security_monitor_sites
    ADD COLUMN IF NOT EXISTS LastHttpErrorCode int NULL,
    ADD COLUMN IF NOT EXISTS LastHttpErrorAtUtc datetime(6) NULL;
