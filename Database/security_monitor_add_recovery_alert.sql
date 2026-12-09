ALTER TABLE security_monitor_sites
    ADD COLUMN IF NOT EXISTS RecoveryAlertPending tinyint(1) NOT NULL DEFAULT 0;
