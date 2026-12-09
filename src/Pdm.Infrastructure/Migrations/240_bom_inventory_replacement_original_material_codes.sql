SET @pdm_sql = IF(EXISTS(SELECT 1 FROM information_schema.columns
    WHERE table_schema = DATABASE() AND table_name = 'bom_item' AND column_name = 'inventory_replacement_original_material_codes'),
    'SELECT 1', 'ALTER TABLE bom_item ADD COLUMN inventory_replacement_original_material_codes JSON NULL');
PREPARE pdm_statement FROM @pdm_sql;
EXECUTE pdm_statement;
DEALLOCATE PREPARE pdm_statement;
