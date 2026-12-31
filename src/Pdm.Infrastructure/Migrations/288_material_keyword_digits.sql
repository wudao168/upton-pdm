-- Keep contiguous digit runs, fold full-width digits, and put a separator between fields.
-- The binary index only supplies candidates. The original matcher still checks every field.
SET @sql=IF(
    EXISTS(
        SELECT 1 FROM information_schema.columns
        WHERE table_schema=DATABASE() AND table_name='material_master' AND column_name='keyword_digits'
    ),
    'SELECT 1',
    'ALTER TABLE material_master ADD COLUMN keyword_digits VARBINARY(1263)
     GENERATED ALWAYS AS (
        REGEXP_REPLACE(
            REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
            REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                CONCAT_WS('' '',material_code,name,specification,brand),
                ''０'',''0''),''１'',''1''),''２'',''2''),''３'',''3''),''４'',''4''),
                ''５'',''5''),''６'',''6''),''７'',''7''),''８'',''8''),''９'',''9''),
            ''[^0-9]+'','' ''
        )
     ) VIRTUAL, ALGORITHM=INPLACE, LOCK=NONE'
);
PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;

SET @sql=IF(
    EXISTS(
        SELECT 1 FROM information_schema.statistics
        WHERE table_schema=DATABASE() AND table_name='material_master' AND index_name='ix_material_keyword_digits'
    ),
    'SELECT 1',
    'ALTER TABLE material_master ADD INDEX ix_material_keyword_digits (is_archived,keyword_digits), ALGORITHM=INPLACE, LOCK=NONE'
);
PREPARE stmt FROM @sql;
EXECUTE stmt;
DEALLOCATE PREPARE stmt;
