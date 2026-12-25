CREATE TABLE IF NOT EXISTS u9_bom_verified_baseline (
    project_id BINARY(16) NOT NULL,
    bom_kind VARCHAR(24) NOT NULL,
    enterprise_code VARCHAR(80) NOT NULL,
    organization_code VARCHAR(80) NOT NULL,
    item_code VARCHAR(160) NOT NULL,
    bom_version VARCHAR(24) NOT NULL,
    revision BIGINT NOT NULL,
    ledger_json JSON NOT NULL,
    PRIMARY KEY (project_id,bom_kind,enterprise_code,organization_code,item_code,bom_version),
    UNIQUE KEY uq_u9_bom_target (enterprise_code,organization_code,item_code,bom_version),
    CONSTRAINT fk_u9_bom_verified_project FOREIGN KEY (project_id) REFERENCES project(id) ON DELETE CASCADE
);
