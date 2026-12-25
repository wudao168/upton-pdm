CREATE TABLE IF NOT EXISTS purchase_cost_sync_setting (
    company_id BINARY(16) NOT NULL PRIMARY KEY,
    row_version BIGINT NOT NULL,
    auto_sync_enabled TINYINT(1) NOT NULL,
    payload_json JSON NOT NULL
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS purchase_cost_sync_run (
    company_id BINARY(16) NOT NULL PRIMARY KEY,
    status VARCHAR(16) NOT NULL,
    actor VARCHAR(100) NOT NULL,
    started_at DATETIME(6) NULL,
    completed_at DATETIME(6) NULL,
    last_success_at DATETIME(6) NULL,
    total INT NOT NULL DEFAULT 0,
    processed INT NOT NULL DEFAULT 0,
    matched INT NOT NULL DEFAULT 0,
    last_error VARCHAR(500) NULL,
    organization_code VARCHAR(50) NULL,
    currency CHAR(3) NULL
) ENGINE=InnoDB;
