CREATE TABLE IF NOT EXISTS u9_material_sync_marker (
    category_code VARCHAR(80) NOT NULL,
    material_code VARCHAR(160) NOT NULL,
    scope_key CHAR(64) CHARACTER SET ascii NOT NULL,
    cycle_id BINARY(16) NOT NULL,
    run_id BINARY(16) NOT NULL,
    source_version VARCHAR(190) NULL,
    material_id BINARY(16) NULL,
    row_version BIGINT NULL,
    is_archived BOOLEAN NULL,
    checked_at DATETIME(6) NULL,
    issue VARCHAR(180) NULL,
    PRIMARY KEY (category_code, material_code),
    INDEX ix_u9_sync_issue (run_id, issue)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

SET @progress_ddl = IF(EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
    AND table_name='u9_material_full_sync_run' AND column_name='progress_json'), 'SELECT 1',
    'ALTER TABLE u9_material_full_sync_run ADD COLUMN progress_json JSON NULL');
PREPARE add_progress FROM @progress_ddl;
EXECUTE add_progress;
DEALLOCATE PREPARE add_progress;
