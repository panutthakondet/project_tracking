ALTER TABLE security_monitor_outages
    ADD COLUMN IF NOT EXISTS FailureDetail varchar(160) NULL;
