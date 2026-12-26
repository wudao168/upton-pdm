CREATE TABLE IF NOT EXISTS historical_bom_job (
    id BINARY(16) NOT NULL PRIMARY KEY,
    company_id BINARY(16) NOT NULL,
    actor_id BINARY(16) NOT NULL,
    scope_id BINARY(16) NOT NULL,
    active TINYINT NULL,
    next_at DATETIME(6) NULL,
    updated_at DATETIME(6) NOT NULL,
    row_version BIGINT NOT NULL,
    header_json JSON NOT NULL,
    UNIQUE KEY uq_history_job_active (company_id,actor_id,scope_id,active),
    KEY ix_history_job_due (next_at),
    KEY ix_history_job_scope (company_id,actor_id,scope_id,updated_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS historical_bom_job_item (
    job_id BINARY(16) NOT NULL,
    position_no INT NOT NULL,
    project_id BINARY(16) NOT NULL,
    input_json JSON NOT NULL,
    result_json JSON NULL,
    result_version BIGINT NOT NULL DEFAULT 0,
    is_failed TINYINT NOT NULL DEFAULT 0,
    PRIMARY KEY (job_id,position_no),
    UNIQUE KEY uq_history_job_project (job_id,project_id),
    KEY ix_history_job_pending (job_id,result_version,position_no),
    CONSTRAINT fk_history_job FOREIGN KEY (job_id) REFERENCES historical_bom_job(id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
