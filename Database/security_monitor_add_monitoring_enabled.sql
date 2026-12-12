ALTER TABLE security_monitor_sites
    ADD COLUMN IF NOT EXISTS MonitoringEnabled tinyint(1) NOT NULL DEFAULT 1;
