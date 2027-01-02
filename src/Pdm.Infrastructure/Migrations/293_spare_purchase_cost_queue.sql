CREATE TABLE IF NOT EXISTS spare_purchase_cost_request (
    id BINARY(16) NOT NULL PRIMARY KEY,
    company_id BINARY(16) NOT NULL,
    actor VARCHAR(100) NOT NULL,
    organization_code VARCHAR(50) NOT NULL,
    currency CHAR(3) NOT NULL,
    material_codes JSON NOT NULL,
    requested_at DATETIME(6) NOT NULL,
    status VARCHAR(16) NOT NULL DEFAULT 'Queued',
    matched INT NOT NULL DEFAULT 0,
    completed_at DATETIME(6) NULL,
    last_error VARCHAR(500) NULL,
    KEY ix_spare_cost_status_company (status, company_id, requested_at)
) ENGINE=InnoDB;
