CREATE TABLE IF NOT EXISTS security_monitor_coops (
    Id int NOT NULL AUTO_INCREMENT,
    Name varchar(200) NOT NULL,
    PRIMARY KEY (Id)
) CHARACTER SET utf8mb4;

CREATE TABLE IF NOT EXISTS security_monitor_sites (
    Id int NOT NULL AUTO_INCREMENT,
    SecurityMonitorCoopId int NOT NULL,
    Kind varchar(20) NOT NULL,
    Url varchar(1000) NULL,
    Host varchar(1000) NULL,
    MonitoringEnabled tinyint(1) NOT NULL DEFAULT 1,
    Status varchar(20) NOT NULL,
    Detail varchar(160) NULL,
    CheckedAtUtc datetime(6) NULL,
    LastHttpErrorCode int NULL,
    LastHttpErrorAtUtc datetime(6) NULL,
    ResponseMilliseconds int NULL,
    ConsecutiveFailures int NOT NULL,
    DownSinceUtc datetime(6) NULL,
    RecoveryAlertPending tinyint(1) NOT NULL DEFAULT 0,
    PRIMARY KEY (Id),
    UNIQUE KEY ix_security_monitor_sites_0 (SecurityMonitorCoopId, Kind)
) CHARACTER SET utf8mb4;

CREATE TABLE IF NOT EXISTS security_monitor_outages (
    Id int NOT NULL AUTO_INCREMENT,
    SiteId int NOT NULL,
    Url varchar(1000) NOT NULL,
    StartedAtUtc datetime(6) NOT NULL,
    EndedAtUtc datetime(6) NULL,
    ResponseMilliseconds int NULL,
    HttpStatusCode int NULL,
    FailedCheckMilliseconds int NULL,
    FailureDetail varchar(160) NULL,
    PRIMARY KEY (Id),
    KEY ix_security_monitor_outages_0 (SiteId, StartedAtUtc)
) CHARACTER SET utf8mb4;
