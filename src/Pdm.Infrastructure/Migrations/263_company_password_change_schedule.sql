SET @password_schedule_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='pdm_user' AND column_name='next_login_password_change_required'
), 'SELECT 1', 'ALTER TABLE pdm_user ADD COLUMN next_login_password_change_required TINYINT(1) NOT NULL DEFAULT 0');
PREPARE password_schedule_stmt FROM @password_schedule_ddl;
EXECUTE password_schedule_stmt;
DEALLOCATE PREPARE password_schedule_stmt;

SET @password_schedule_ddl = IF(EXISTS (
    SELECT 1 FROM information_schema.columns
    WHERE table_schema=DATABASE() AND table_name='project_organization' AND column_name='password_change_schedule_version'
), 'SELECT 1', 'ALTER TABLE project_organization ADD COLUMN password_change_schedule_version BIGINT NOT NULL DEFAULT 0');
PREPARE password_schedule_stmt FROM @password_schedule_ddl;
EXECUTE password_schedule_stmt;
DEALLOCATE PREPARE password_schedule_stmt;
