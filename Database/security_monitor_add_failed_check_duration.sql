ALTER TABLE security_monitor_outages
    ADD COLUMN IF NOT EXISTS FailedCheckMilliseconds int NULL;
