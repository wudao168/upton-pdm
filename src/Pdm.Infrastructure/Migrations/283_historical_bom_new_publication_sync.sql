-- 迁移记账前如果进程退出，重试时应保留已添加的列及已写入的发布状态。
SET @historical_publication_sql = IF(EXISTS(
    SELECT 1
    FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='release_package'
      AND column_name='enables_historical_bom_sync'),
    'SELECT 1',
    'ALTER TABLE release_package ADD COLUMN enables_historical_bom_sync TINYINT(1) NOT NULL DEFAULT 0');
PREPARE historical_publication_ddl FROM @historical_publication_sql;
EXECUTE historical_publication_ddl;
DEALLOCATE PREPARE historical_publication_ddl;
