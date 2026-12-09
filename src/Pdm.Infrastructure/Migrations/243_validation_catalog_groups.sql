CREATE TABLE IF NOT EXISTS validation_check_category_group (
    id BINARY(16) NOT NULL PRIMARY KEY,
    name VARCHAR(150) NOT NULL,
    row_version BIGINT NOT NULL DEFAULT 1,
    UNIQUE KEY ux_validation_check_category_group_name (name)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS quality_validation_check_category_group LIKE validation_check_category_group;

SET @catalog_group_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='validation_check_category' AND column_name='group_id'
), 'SELECT 1', 'ALTER TABLE validation_check_category ADD COLUMN group_id BINARY(16) NULL');
PREPARE catalog_group_stmt FROM @catalog_group_ddl;
EXECUTE catalog_group_stmt;
DEALLOCATE PREPARE catalog_group_stmt;

SET @catalog_group_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.referential_constraints
    WHERE constraint_schema=DATABASE() AND table_name='validation_check_category'
      AND constraint_name='fk_validation_check_category_group'
), 'SELECT 1', 'ALTER TABLE validation_check_category ADD CONSTRAINT fk_validation_check_category_group FOREIGN KEY (group_id) REFERENCES validation_check_category_group(id) ON DELETE RESTRICT');
PREPARE catalog_group_stmt FROM @catalog_group_ddl;
EXECUTE catalog_group_stmt;
DEALLOCATE PREPARE catalog_group_stmt;

SET @catalog_group_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='quality_validation_check_category' AND column_name='group_id'
), 'SELECT 1', 'ALTER TABLE quality_validation_check_category ADD COLUMN group_id BINARY(16) NULL');
PREPARE catalog_group_stmt FROM @catalog_group_ddl;
EXECUTE catalog_group_stmt;
DEALLOCATE PREPARE catalog_group_stmt;

SET @catalog_group_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.referential_constraints
    WHERE constraint_schema=DATABASE() AND table_name='quality_validation_check_category'
      AND constraint_name='fk_quality_validation_check_category_group'
), 'SELECT 1', 'ALTER TABLE quality_validation_check_category ADD CONSTRAINT fk_quality_validation_check_category_group FOREIGN KEY (group_id) REFERENCES quality_validation_check_category_group(id) ON DELETE RESTRICT');
PREPARE catalog_group_stmt FROM @catalog_group_ddl;
EXECUTE catalog_group_stmt;
DEALLOCATE PREPARE catalog_group_stmt;

INSERT INTO validation_check_category_group (id,name) VALUES
    (UUID_TO_BIN('6c8c3f74-9173-452d-85d5-a79000e61001'),'整体外观'),
    (UUID_TO_BIN('6c8c3f74-9173-452d-85d5-a79000e61002'),'设备安全'),
    (UUID_TO_BIN('6c8c3f74-9173-452d-85d5-a79000e61003'),'装配工艺'),
    (UUID_TO_BIN('6c8c3f74-9173-452d-85d5-a79000e61004'),'测漏'),
    (UUID_TO_BIN('6c8c3f74-9173-452d-85d5-a79000e61005'),'氦检')
ON DUPLICATE KEY UPDATE id=validation_check_category_group.id;
