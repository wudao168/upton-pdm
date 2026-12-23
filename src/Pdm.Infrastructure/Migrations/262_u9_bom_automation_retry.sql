CREATE TABLE IF NOT EXISTS u9_bom_automation_retry (
    project_id BINARY(16) NOT NULL,
    bom_kind VARCHAR(24) NOT NULL,
    message VARCHAR(1000) NOT NULL,
    attempts INT NOT NULL DEFAULT 0,
    updated_at DATETIME(6) NOT NULL,
    next_attempt_at DATETIME(6) NOT NULL,
    PRIMARY KEY (project_id, bom_kind),
    KEY ix_u9_bom_retry_due (next_attempt_at),
    CONSTRAINT fk_u9_bom_retry_project FOREIGN KEY (project_id) REFERENCES project(id) ON DELETE CASCADE
);
