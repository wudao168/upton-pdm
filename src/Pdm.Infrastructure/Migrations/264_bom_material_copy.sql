SET @bom_copy_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='bom_item' AND column_name='copied_from_bom_item_id'
), 'SELECT 1', 'ALTER TABLE bom_item ADD COLUMN copied_from_bom_item_id BINARY(16) NULL');
PREPARE bom_copy_stmt FROM @bom_copy_ddl;
EXECUTE bom_copy_stmt;
DEALLOCATE PREPARE bom_copy_stmt;

SET @bom_copy_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='bom_item' AND column_name='copied_from_release_package_id'
), 'SELECT 1', 'ALTER TABLE bom_item ADD COLUMN copied_from_release_package_id BINARY(16) NULL');
PREPARE bom_copy_stmt FROM @bom_copy_ddl;
EXECUTE bom_copy_stmt;
DEALLOCATE PREPARE bom_copy_stmt;
