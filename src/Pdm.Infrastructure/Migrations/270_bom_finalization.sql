CREATE TABLE IF NOT EXISTS bom_finalization (
    sequence_no BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    id BINARY(16) NOT NULL UNIQUE,
    project_id BINARY(16) NOT NULL,
    bom_kind VARCHAR(24) NOT NULL,
    release_package_id BINARY(16) NOT NULL,
    package_number VARCHAR(100) NOT NULL,
    finalized_at DATETIME(6) NOT NULL,
    finalized_by VARCHAR(255) NOT NULL,
    INDEX ix_bom_finalization_latest (project_id, bom_kind, sequence_no),
    CONSTRAINT fk_bom_finalization_release FOREIGN KEY (release_package_id) REFERENCES release_package(id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
