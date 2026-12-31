SET @sql = IF(
    EXISTS(
        SELECT 1 FROM information_schema.statistics
        WHERE table_schema=DATABASE() AND table_name='material_master' AND index_name='ix_material_keyword_brand'
    ),
    'SELECT 1',
    'ALTER TABLE material_master ADD INDEX ix_material_keyword_brand (is_archived,brand), ALGORITHM=INPLACE, LOCK=NONE'
);
PREPARE pdm_material_keyword_brand_ddl FROM @sql;
EXECUTE pdm_material_keyword_brand_ddl;
DEALLOCATE PREPARE pdm_material_keyword_brand_ddl;
