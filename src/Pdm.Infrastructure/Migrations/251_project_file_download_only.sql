ALTER TABLE project_file ADD COLUMN download_only TINYINT(1) NOT NULL DEFAULT 0;

UPDATE project_application_presales_upload p
INNER JOIN project_file_version v ON v.id=p.id
INNER JOIN project_file f ON f.id=v.project_file_id
SET f.download_only=1;
