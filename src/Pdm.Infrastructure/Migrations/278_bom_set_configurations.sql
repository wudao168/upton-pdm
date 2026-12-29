CREATE TABLE IF NOT EXISTS bom_set_configuration_version (
    project_id BINARY(16) NOT NULL,
    bom_kind VARCHAR(24) NOT NULL,
    revision BIGINT NOT NULL,
    demand_sets INT NOT NULL,
    bom_fingerprint CHAR(64) NOT NULL,
    configurations_json JSON NOT NULL,
    created_at DATETIME(6) NOT NULL,
    created_by VARCHAR(255) NOT NULL,
    PRIMARY KEY (project_id, bom_kind, revision),
    CONSTRAINT fk_bom_set_configuration_project FOREIGN KEY (project_id) REFERENCES project(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
