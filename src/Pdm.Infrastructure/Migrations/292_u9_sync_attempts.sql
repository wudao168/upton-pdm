CREATE TABLE IF NOT EXISTS u9_sync_attempt (
    id BINARY(16) NOT NULL PRIMARY KEY,
    job VARCHAR(24) CHARACTER SET ascii NOT NULL,
    company_key CHAR(32) CHARACTER SET ascii NOT NULL,
    lane VARCHAR(24) CHARACTER SET ascii NOT NULL,
    automatic BOOLEAN NOT NULL,
    retry_number TINYINT UNSIGNED NOT NULL,
    scheduled_at DATETIME(6) NOT NULL,
    started_at DATETIME(6) NOT NULL,
    finished_at DATETIME(6) NULL,
    status VARCHAR(16) CHARACTER SET ascii NOT NULL,
    error_text VARCHAR(240) NULL,
    stages_json JSON NULL,
    INDEX ix_u9_sync_attempt_job (job, company_key, started_at),
    INDEX ix_u9_sync_attempt_lane (job, company_key, lane, automatic, started_at)
) ENGINE=InnoDB;
