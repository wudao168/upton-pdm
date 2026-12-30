-- 旧明细批次以 Web JSON 保存母件。仅为批次表建立查找索引，不扫描所有工作行。
SET @history_sql = IF(
    EXISTS(SELECT 1 FROM information_schema.columns
        WHERE table_schema=DATABASE() AND table_name='bom_history_detail_batch' AND column_name='mother_code'),
    'SELECT 1',
    'ALTER TABLE bom_history_detail_batch ADD COLUMN mother_code VARCHAR(100)
        GENERATED ALWAYS AS (JSON_UNQUOTE(JSON_EXTRACT(snapshot_json,''$.mother''))) VIRTUAL'
);
PREPARE history_ddl FROM @history_sql;
EXECUTE history_ddl;
DEALLOCATE PREPARE history_ddl;

SET @history_sql = IF(
    EXISTS(SELECT 1 FROM information_schema.statistics
        WHERE table_schema=DATABASE() AND table_name='bom_history_detail_batch' AND index_name='ix_history_mother'),
    'SELECT 1',
    'ALTER TABLE bom_history_detail_batch ADD INDEX ix_history_mother (mother_code,company_id,project_id,bom_kind)'
);
PREPARE history_ddl FROM @history_sql;
EXECUTE history_ddl;
DEALLOCATE PREPARE history_ddl;
