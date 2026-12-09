SET @pdm_sql = IF(EXISTS(SELECT 1 FROM information_schema.columns
    WHERE table_schema = DATABASE() AND table_name = 'standard_library_category' AND column_name = 'icon_key'),
    'SELECT 1', 'ALTER TABLE standard_library_category ADD COLUMN icon_key VARCHAR(40) NULL');
PREPARE pdm_statement FROM @pdm_sql;
EXECUTE pdm_statement;
DEALLOCATE PREPARE pdm_statement;
