SET @pdm_sql = IF(EXISTS(SELECT 1 FROM information_schema.columns
    WHERE table_schema = DATABASE() AND table_name = 'gage_study' AND column_name = 'report_kind'),
    'SELECT 1',
    'ALTER TABLE gage_study ADD COLUMN report_kind TINYINT NOT NULL DEFAULT 0,
        ADD INDEX ix_gage_owner_kind_saved(company_id,owner_id,report_kind,saved DESC,id DESC),
        ADD INDEX ix_gage_project_kind_saved(company_id,project_id,report_kind,saved DESC,id DESC,owner_id DESC)');
PREPARE pdm_statement FROM @pdm_sql;
EXECUTE pdm_statement;
DEALLOCATE PREPARE pdm_statement;
