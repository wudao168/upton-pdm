SET @sql = IF(
    EXISTS(SELECT 1 FROM information_schema.statistics WHERE table_schema=DATABASE() AND table_name='cycle_time_scheme' AND index_name='ix_cycle_time_scheme_owner_history'),
    'SELECT 1',
    'ALTER TABLE cycle_time_scheme ADD INDEX ix_cycle_time_scheme_owner_history (company_id, saved_by, saved_at DESC, id DESC), ALGORITHM=INPLACE, LOCK=NONE'
);
PREPARE pdm_cycle_time_owner_ddl FROM @sql;
EXECUTE pdm_cycle_time_owner_ddl;
DEALLOCATE PREPARE pdm_cycle_time_owner_ddl;
