SET @bom_fill_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='bom_item' AND column_name='master_filled_fields'
), 'SELECT 1', 'ALTER TABLE bom_item ADD COLUMN master_filled_fields TINYINT UNSIGNED NOT NULL DEFAULT 0');
PREPARE bom_fill_stmt FROM @bom_fill_ddl;
EXECUTE bom_fill_stmt;
DEALLOCATE PREPARE bom_fill_stmt;
