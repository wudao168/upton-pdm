CREATE TABLE IF NOT EXISTS process_inspection_catalog (
    project_id BINARY(16) PRIMARY KEY,
    templates JSON NOT NULL,
    row_version BIGINT NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS process_inspection_result (
    project_id BINARY(16) NOT NULL,
    id BINARY(16) NOT NULL,
    original_id BINARY(16),
    payload_json JSON NOT NULL,
    created_at DATETIME(6) NOT NULL,
    PRIMARY KEY(project_id,id),
    INDEX ix_inspection_history(project_id,created_at),
    INDEX ix_inspection_original(project_id,original_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS process_inspection_file (
    project_id BINARY(16) NOT NULL,
    id BINARY(16) NOT NULL,
    content MEDIUMBLOB NOT NULL,
    PRIMARY KEY(project_id,id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
