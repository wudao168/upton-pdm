CREATE TABLE IF NOT EXISTS production_tracking_policy (
    company_id BINARY(16) NOT NULL,
    row_version BIGINT NOT NULL,
    effective_at DATETIME(6) NOT NULL,
    enabled TINYINT(1) NOT NULL,
    actor VARCHAR(255) NOT NULL,
    PRIMARY KEY (company_id, row_version),
    INDEX ix_production_tracking_policy_at (company_id, effective_at, row_version)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
