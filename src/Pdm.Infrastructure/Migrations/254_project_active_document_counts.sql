-- 项目图档统计只读在用图档的标识、项目、文件名和类型。InnoDB 二级索引已携带主键 id。
SET @sql = IF(
    EXISTS(SELECT 1 FROM information_schema.statistics WHERE table_schema=DATABASE()
        AND table_name='document' AND index_name='ix_document_project_active_counts'),
    'SELECT 1',
    'ALTER TABLE document ADD INDEX ix_document_project_active_counts
        (project_id,deleted_at,purged_at,kind,file_name), ALGORITHM=INPLACE, LOCK=NONE'
);
PREPARE pdm_document_counts_ddl FROM @sql;
EXECUTE pdm_document_counts_ddl;
DEALLOCATE PREPARE pdm_document_counts_ddl;
