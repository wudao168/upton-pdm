CREATE TABLE IF NOT EXISTS bom_history_detail_batch (
    id BINARY(16) NOT NULL PRIMARY KEY,
    company_id BINARY(16) NOT NULL,
    project_id BINARY(16) NOT NULL,
    bom_kind VARCHAR(32) NOT NULL,
    sequence_no BIGINT NOT NULL AUTO_INCREMENT UNIQUE,
    snapshot_json LONGTEXT NOT NULL,
    INDEX ix_history_detail_latest(company_id,project_id,bom_kind,sequence_no)
);
