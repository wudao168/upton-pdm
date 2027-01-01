CREATE TABLE IF NOT EXISTS u9_procurement_read_cycle (
    id TINYINT UNSIGNED NOT NULL PRIMARY KEY,
    scope_key CHAR(64) CHARACTER SET ascii NOT NULL,
    cycle_id BINARY(16) NOT NULL,
    attempt_id BINARY(16) NOT NULL,
    baseline_id BINARY(16) NULL,
    full_read BOOLEAN NOT NULL,
    completed BOOLEAN NOT NULL,
    last_full_at DATETIME(6) NULL
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS u9_procurement_read_page (
    query_key CHAR(64) CHARACTER SET ascii NOT NULL,
    page_number INT UNSIGNED NOT NULL,
    cycle_id BINARY(16) NOT NULL,
    payload MEDIUMBLOB NOT NULL,
    checksum BINARY(32) NOT NULL,
    PRIMARY KEY (query_key, page_number)
) ENGINE=InnoDB;

SET @proc_progress_ddl = IF(EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
    AND table_name='u9_procurement_sync_run' AND column_name='progress_json'), 'SELECT 1',
    'ALTER TABLE u9_procurement_sync_run ADD COLUMN progress_json JSON NULL');
PREPARE add_proc_progress FROM @proc_progress_ddl;
EXECUTE add_proc_progress;
DEALLOCATE PREPARE add_proc_progress;
