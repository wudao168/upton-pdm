SET @pdm_sql = IF(EXISTS(SELECT 1 FROM information_schema.statistics
    WHERE table_schema = DATABASE() AND table_name = 'gage_study' AND index_name = 'ix_gage_project_saved'),
    'SELECT 1', 'CREATE INDEX ix_gage_project_saved ON gage_study(company_id,project_id,saved DESC,id DESC,owner_id DESC)');
PREPARE pdm_statement FROM @pdm_sql;
EXECUTE pdm_statement;
DEALLOCATE PREPARE pdm_statement;
