-- MySQL 8.4 的每条 DDL 单独提交。迁移台账未登记时，区分尚未开始、已加列和已收紧快照约束三个阶段。
SELECT COUNT(*),
       SUM(extra = '' AND (column_default IS NULL OR column_name = 'version_status') AND
           CASE column_name
             WHEN 'version_status' THEN column_type = 'varchar(30)' AND is_nullable = 'NO'
                  AND CAST(column_default AS BINARY) = 'Work' AND collation_name = 'utf8mb4_0900_ai_ci'
             WHEN 'source_description' THEN column_type = 'varchar(500)' AND is_nullable = 'YES'
                  AND collation_name = 'utf8mb4_0900_ai_ci'
             WHEN 'source_version_id' THEN column_type = 'binary(16)' AND is_nullable = 'YES'
             WHEN 'approval_task_id' THEN column_type = 'binary(16)' AND is_nullable = 'YES'
             WHEN 'release_package_id' THEN column_type = 'binary(16)' AND is_nullable = 'YES'
             ELSE column_type = 'json'
           END),
       COUNT(CASE WHEN column_type = 'json' AND is_nullable = 'YES' THEN 1 END)
INTO @dv_columns, @dv_matching_columns, @dv_nullable
FROM information_schema.columns
WHERE table_schema = DATABASE() AND table_name = 'document_version'
  AND column_name IN ('version_status', 'property_snapshot_json', 'reference_snapshot_json',
                      'mechanical_bom_snapshot_json', 'electrical_bom_snapshot_json',
                      'source_version_id', 'source_description', 'approval_task_id', 'release_package_id');

SELECT COUNT(*),
       SUM(k.table_name = 'document_version' AND k.ordinal_position = 1
           AND k.referenced_table_schema = DATABASE() AND k.referenced_column_name = 'id'
           AND r.update_rule IN ('NO ACTION', 'RESTRICT') AND r.delete_rule IN ('NO ACTION', 'RESTRICT')
           AND (k.constraint_name, k.column_name, k.referenced_table_name) IN (
              ('fk_document_version_source', 'source_version_id', 'document_version'),
              ('fk_document_version_approval', 'approval_task_id', 'approval_task'),
              ('fk_document_version_release_package', 'release_package_id', 'release_package')))
INTO @dv_keys, @dv_matching_keys
FROM information_schema.key_column_usage k
JOIN information_schema.referential_constraints r
  ON r.constraint_schema = k.constraint_schema AND r.constraint_name = k.constraint_name AND r.table_name = k.table_name
WHERE k.constraint_schema = DATABASE()
  AND k.constraint_name IN ('fk_document_version_source', 'fk_document_version_approval', 'fk_document_version_release_package');

-- 两个非唯一索引共有三个有序列项。
SELECT COUNT(*),
       SUM(non_unique = 1 AND index_type = 'BTREE' AND sub_part IS NULL AND collation = 'A' AND is_visible = 'YES'
           AND (index_name, seq_in_index, column_name) IN (
              ('ix_document_version_created', 1, 'document_id'),
              ('ix_document_version_created', 2, 'created_at'),
              ('ix_document_version_source', 1, 'source_version_id')))
INTO @dv_parts, @dv_matching_parts
FROM information_schema.statistics
WHERE table_schema = DATABASE() AND table_name = 'document_version'
  AND index_name IN ('ix_document_version_created', 'ix_document_version_source');

SELECT COUNT(*),
       SUM(event_object_table = 'document_version' AND action_timing = 'BEFORE'
           AND (trigger_name, event_manipulation, CAST(TRIM(TRAILING ';' FROM TRIM(action_statement)) AS BINARY)) IN (
               ('document_version_immutable_update', 'UPDATE', 'SIGNAL SQLSTATE ''45000'' SET MESSAGE_TEXT = ''Document versions are immutable'''),
               ('document_version_immutable_delete', 'DELETE', 'SIGNAL SQLSTATE ''45000'' SET MESSAGE_TEXT = ''Document versions cannot be deleted''')))
INTO @dv_triggers, @dv_matching_triggers
FROM information_schema.triggers
WHERE trigger_schema = DATABASE() AND trigger_name IN ('document_version_immutable_update', 'document_version_immutable_delete');

-- SIGNAL 不能 PREPARE。遇到不符合任一已知阶段的结构时，在预编译时以明确的错误标识终止，不尝试修补数据。
SET @dv_sql = CASE
WHEN @dv_columns = 0 AND @dv_keys = 0 AND @dv_parts = 0 AND @dv_triggers = 0 THEN
'ALTER TABLE document_version
    ADD COLUMN version_status VARCHAR(30) NOT NULL DEFAULT ''Work'' AFTER revision_label,
    ADD COLUMN property_snapshot_json JSON NULL AFTER comment,
    ADD COLUMN reference_snapshot_json JSON NULL AFTER property_snapshot_json,
    ADD COLUMN mechanical_bom_snapshot_json JSON NULL AFTER reference_snapshot_json,
    ADD COLUMN electrical_bom_snapshot_json JSON NULL AFTER mechanical_bom_snapshot_json,
    ADD COLUMN source_version_id BINARY(16) NULL AFTER electrical_bom_snapshot_json,
    ADD COLUMN source_description VARCHAR(500) NULL AFTER source_version_id,
    ADD COLUMN approval_task_id BINARY(16) NULL AFTER source_description,
    ADD COLUMN release_package_id BINARY(16) NULL AFTER approval_task_id,
    ADD CONSTRAINT fk_document_version_source FOREIGN KEY (source_version_id) REFERENCES document_version(id),
    ADD CONSTRAINT fk_document_version_approval FOREIGN KEY (approval_task_id) REFERENCES approval_task(id),
    ADD CONSTRAINT fk_document_version_release_package FOREIGN KEY (release_package_id) REFERENCES release_package(id),
    ADD KEY ix_document_version_created (document_id, created_at),
    ADD KEY ix_document_version_source (source_version_id)'
WHEN @dv_columns = 9 AND @dv_matching_columns = 9 AND @dv_nullable IN (0, 4)
 AND @dv_keys = 3 AND @dv_matching_keys = 3 AND @dv_parts = 3 AND @dv_matching_parts = 3
 AND (@dv_triggers = 0 OR (@dv_nullable = 0 AND @dv_matching_triggers = @dv_triggers)) THEN 'DO 0'
ELSE 'SELECT `002_document_version_列或外键或索引或触发器不匹配_请核对迁移结构`'
END;
PREPARE dv_stmt FROM @dv_sql;
EXECUTE dv_stmt;
DEALLOCATE PREPARE dv_stmt;

UPDATE document_version
SET property_snapshot_json = COALESCE(property_snapshot_json, JSON_OBJECT()),
    reference_snapshot_json = COALESCE(reference_snapshot_json, JSON_OBJECT(
        'nodeId', '00000000-0000-0000-0000-000000000000',
        'documentId', NULL,
        'instancePath', '',
        'fileName', '',
        'displayName', '',
        'kind', 5,
        'revision', NULL,
        'configuration', '',
        'quantity', 1,
        'status', 2,
        'isSuppressed', FALSE,
        'children', JSON_ARRAY())),
    mechanical_bom_snapshot_json = COALESCE(mechanical_bom_snapshot_json, JSON_ARRAY()),
    electrical_bom_snapshot_json = COALESCE(electrical_bom_snapshot_json, JSON_ARRAY())
WHERE property_snapshot_json IS NULL OR reference_snapshot_json IS NULL
   OR mechanical_bom_snapshot_json IS NULL OR electrical_bom_snapshot_json IS NULL;

SET @dv_sql = IF(@dv_columns = 0 OR @dv_nullable = 4,
'ALTER TABLE document_version
    MODIFY property_snapshot_json JSON NOT NULL,
    MODIFY reference_snapshot_json JSON NOT NULL,
    MODIFY mechanical_bom_snapshot_json JSON NOT NULL,
    MODIFY electrical_bom_snapshot_json JSON NOT NULL', 'DO 0');
PREPARE dv_stmt FROM @dv_sql;
EXECUTE dv_stmt;
DEALLOCATE PREPARE dv_stmt;

CREATE TRIGGER IF NOT EXISTS document_version_immutable_update
BEFORE UPDATE ON document_version
FOR EACH ROW
SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Document versions are immutable';

CREATE TRIGGER IF NOT EXISTS document_version_immutable_delete
BEFORE DELETE ON document_version
FOR EACH ROW
SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Document versions cannot be deleted';
