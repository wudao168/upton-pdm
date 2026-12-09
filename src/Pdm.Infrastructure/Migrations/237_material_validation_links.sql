CREATE TABLE IF NOT EXISTS material_validation_link (
    company_id BINARY(16) NOT NULL, material_id BINARY(16) NOT NULL, catalog_item_id BINARY(16) NOT NULL,
    PRIMARY KEY(company_id,material_id,catalog_item_id),
    FOREIGN KEY(material_id) REFERENCES material_master(id) ON DELETE CASCADE,
    FOREIGN KEY(catalog_item_id) REFERENCES validation_check_item(id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS material_validation_changed (
    company_id BINARY(16) NOT NULL, material_id BINARY(16) NOT NULL,
    PRIMARY KEY(company_id,material_id),
    FOREIGN KEY(material_id) REFERENCES material_master(id) ON DELETE CASCADE
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS material_validation_work (
    project_id BINARY(16) PRIMARY KEY,
    queued_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    FOREIGN KEY(project_id) REFERENCES project(id) ON DELETE CASCADE
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS material_validation_history (
    project_id BINARY(16) NOT NULL, catalog_item_id BINARY(16) NOT NULL,
    PRIMARY KEY(project_id,catalog_item_id),
    FOREIGN KEY(project_id) REFERENCES project(id) ON DELETE CASCADE,
    FOREIGN KEY(catalog_item_id) REFERENCES validation_check_item(id) ON DELETE CASCADE
) ENGINE=InnoDB;

SET @mv_index_sql = IF(EXISTS(SELECT 1 FROM information_schema.statistics WHERE table_schema=DATABASE()
    AND table_name='material_master' AND column_name='u9_item_code' AND seq_in_index=1), 'SELECT 1',
    'CREATE INDEX ix_mv_material_u9 ON material_master(u9_item_code)');
PREPARE mv_index FROM @mv_index_sql;
EXECUTE mv_index;
DEALLOCATE PREPARE mv_index;
