-- MySQL 的 DDL 会隐式提交。重试时跳过已完成的结构变更，保留已冻结的申请数据。
SET @material_application_ddl = IF(EXISTS(
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='material_code_application'
      AND column_name='header_project_id'),
    'SELECT 1',
    'ALTER TABLE material_code_application
        DROP FOREIGN KEY fk_material_application_project,
        DROP FOREIGN KEY fk_material_application_bom_item,
        ADD COLUMN header_project_id BINARY(16) NULL,
        ADD COLUMN company_id BINARY(16) NULL,
        ADD COLUMN source_project_code VARCHAR(120) NULL,
        ADD COLUMN source_project_name VARCHAR(250) NULL,
        ADD COLUMN request_snapshot JSON NULL');
PREPARE material_application_stmt FROM @material_application_ddl;
EXECUTE material_application_stmt;
DEALLOCATE PREPARE material_application_stmt;

UPDATE material_code_application SET header_project_id=project_id
WHERE bom_header_kind IS NOT NULL AND header_project_id IS NULL;

SET @material_application_ddl = IF(EXISTS(
    SELECT 1 FROM information_schema.table_constraints
    WHERE constraint_schema=DATABASE() AND table_name='material_code_application'
      AND constraint_name='fk_material_application_header_project' AND constraint_type='FOREIGN KEY'),
    'SELECT 1',
    'ALTER TABLE material_code_application ADD CONSTRAINT fk_material_application_header_project
        FOREIGN KEY (header_project_id) REFERENCES project(id) ON DELETE CASCADE');
PREPARE material_application_stmt FROM @material_application_ddl;
EXECUTE material_application_stmt;
DEALLOCATE PREPARE material_application_stmt;

UPDATE material_code_application a
INNER JOIN project p ON p.id=a.project_id
LEFT JOIN bom_item b ON b.id=a.bom_item_id AND b.project_id=a.project_id
SET a.company_id=p.organization_id,
    a.source_project_code=p.code,
    a.source_project_name=p.name,
    a.request_snapshot=CASE WHEN b.bom_kind IN ('Standard','Electrical') THEN
        JSON_OBJECT('kind',b.bom_kind,'name',b.name,'drawingNumber',b.drawing_number,'unit',b.unit,
            'specification',b.specification,'brand',b.brand,'material',b.material,'surfaceTreatment',b.surface_treatment,
            'weight',b.weight,'remark',b.remark) END
WHERE a.bom_header_kind IS NULL AND a.source_project_code IS NULL;

SET @material_application_ddl = IF(EXISTS(
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='u9_material_sync_task'
      AND column_name='material_code_application_id'),
    'SELECT 1',
    'ALTER TABLE u9_material_sync_task ADD COLUMN material_code_application_id BINARY(16) NULL');
PREPARE material_application_stmt FROM @material_application_ddl;
EXECUTE material_application_stmt;
DEALLOCATE PREPARE material_application_stmt;
