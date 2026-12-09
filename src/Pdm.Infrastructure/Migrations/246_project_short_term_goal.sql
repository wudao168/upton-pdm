CREATE TABLE IF NOT EXISTS project_short_term_goal (
    project_id BINARY(16) NOT NULL PRIMARY KEY,
    content VARCHAR(1000) NOT NULL,
    due_date DATE NOT NULL,
    recipient VARCHAR(128) NOT NULL,
    updated_by VARCHAR(128) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    row_version BIGINT NOT NULL,
    CONSTRAINT fk_project_short_term_goal_project FOREIGN KEY (project_id) REFERENCES project(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
