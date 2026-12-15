CREATE TABLE IF NOT EXISTS workshop_layout_revision (
    company_id BINARY(16) NOT NULL,
    row_version BIGINT NOT NULL,
    business_date DATE NOT NULL,
    change_json JSON NOT NULL,
    snapshot_json JSON NOT NULL,
    PRIMARY KEY(company_id, row_version),
    INDEX ix_workshop_date(company_id, business_date, row_version)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
