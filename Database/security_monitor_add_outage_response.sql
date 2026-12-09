ALTER TABLE security_monitor_outages
    ADD COLUMN IF NOT EXISTS ResponseMilliseconds int NULL,
    ADD COLUMN IF NOT EXISTS HttpStatusCode int NULL;
