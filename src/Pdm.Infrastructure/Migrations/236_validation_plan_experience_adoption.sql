SET @pdm_adoption_ddl = IF(
    EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'project_validation_plan_item' AND column_name = 'source_adoption_id'),
    'SELECT 1',
    'ALTER TABLE project_validation_plan_item
        ADD COLUMN source_adoption_id BINARY(16) NULL,
        ADD UNIQUE KEY ux_validation_plan_source_adoption (plan_id, source_adoption_id)'
);
PREPARE pdm_adoption_migration FROM @pdm_adoption_ddl;
EXECUTE pdm_adoption_migration;
DEALLOCATE PREPARE pdm_adoption_migration;

SET @pdm_adoption_ddl = IF(
    EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'quality_project_validation_plan_item' AND column_name = 'source_adoption_id'),
    'SELECT 1',
    'ALTER TABLE quality_project_validation_plan_item
        ADD COLUMN source_adoption_id BINARY(16) NULL,
        ADD UNIQUE KEY ux_validation_plan_source_adoption (plan_id, source_adoption_id)'
);
PREPARE pdm_adoption_migration FROM @pdm_adoption_ddl;
EXECUTE pdm_adoption_migration;
DEALLOCATE PREPARE pdm_adoption_migration;
