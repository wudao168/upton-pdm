CREATE TABLE IF NOT EXISTS procurement_return_review (
    sequence_no BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    id BINARY(16) NOT NULL UNIQUE,
    project_id BINARY(16) NOT NULL,
    organization_code VARCHAR(50) NOT NULL,
    material_code VARCHAR(160) NOT NULL,
    po_line_id VARCHAR(80) NOT NULL,
    snapshot_run_id BINARY(16) NOT NULL,
    evidence_key VARCHAR(255) NOT NULL,
    status VARCHAR(24) NOT NULL,
    returned_quantity DECIMAL(24,9) NOT NULL,
    confirmed_replacement_quantity DECIMAL(24,9) NOT NULL,
    note TEXT NOT NULL,
    reviewed_by VARCHAR(255) NOT NULL,
    reviewed_at DATETIME(6) NOT NULL,
    INDEX ix_procurement_return_latest (project_id, organization_code, material_code, po_line_id, sequence_no),
    CONSTRAINT fk_procurement_return_project FOREIGN KEY (project_id) REFERENCES project(id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_as_ci;

-- 采购行号仅在来源组织内唯一。保留原快照，并允许不同组织使用相同行号。
SET @procurement_index_sql = IF(EXISTS(
    SELECT 1 FROM information_schema.statistics
    WHERE table_schema=DATABASE() AND table_name='u9_procurement_snapshot'
      AND index_name='uq_u9_procurement_snapshot_line' AND column_name='organization_code'),
    'SELECT 1',
    'ALTER TABLE u9_procurement_snapshot
       DROP INDEX uq_u9_procurement_snapshot_line,
       ADD UNIQUE KEY uq_u9_procurement_snapshot_line (snapshot_run_id, organization_code, record_kind, line_id)');
PREPARE procurement_index_stmt FROM @procurement_index_sql;
EXECUTE procurement_index_stmt;
DEALLOCATE PREPARE procurement_index_stmt;
