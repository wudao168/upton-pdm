-- 保留已完成任务和批次的原始回执。仅在删除主档时将外键转为历史标识。
SET @header_task_sql = IF(EXISTS(
    SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
      AND table_name='u9_material_sync_task' AND column_name='removed_material_id'),
    'SELECT 1',
    'ALTER TABLE u9_material_sync_task
       MODIFY COLUMN material_id BINARY(16) NULL,
       ADD COLUMN removed_material_id BINARY(16) NULL,
       ADD COLUMN removed_material_code VARCHAR(160) NULL,
       ADD CONSTRAINT ck_u9_task_material_history CHECK (
         (material_id IS NOT NULL AND removed_material_id IS NULL AND removed_material_code IS NULL)
         OR (material_id IS NULL AND removed_material_id IS NOT NULL AND removed_material_code IS NOT NULL
             AND status IN (''Succeeded'', ''Superseded'')))');
PREPARE header_task_stmt FROM @header_task_sql;
EXECUTE header_task_stmt;
DEALLOCATE PREPARE header_task_stmt;
