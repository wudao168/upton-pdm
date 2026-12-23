CREATE TABLE IF NOT EXISTS project_work_control (
    project_id BINARY(16) NOT NULL PRIMARY KEY,
    stage VARCHAR(32) NULL,
    row_version BIGINT NOT NULL,
    effects_pending BOOLEAN NOT NULL,
    payload_json JSON NOT NULL,
    KEY ix_project_work_control_pending (effects_pending),
    CONSTRAINT fk_project_work_control_project FOREIGN KEY (project_id) REFERENCES project(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
