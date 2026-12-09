CREATE TABLE IF NOT EXISTS project_gallery_pin (
    pin_sequence BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    project_id BINARY(16) NOT NULL,
    file_id BINARY(16) NOT NULL,
    pinned_by VARCHAR(100) NOT NULL,
    pinned_at DATETIME(6) NOT NULL,
    UNIQUE KEY ux_project_gallery_pin (project_id,file_id),
    KEY ix_project_gallery_pin_file (file_id),
    CONSTRAINT fk_gallery_pin_project FOREIGN KEY (project_id) REFERENCES project(id) ON DELETE CASCADE,
    CONSTRAINT fk_gallery_pin_file FOREIGN KEY (file_id) REFERENCES project_file(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS project_gallery_batch_receipt (
    project_id BINARY(16) NOT NULL,
    operation_id BINARY(16) NOT NULL,
    actor VARCHAR(100) NOT NULL,
    request_hash CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    matched INT NOT NULL,
    changed INT NOT NULL,
    skipped INT NOT NULL,
    committed_at DATETIME(6) NOT NULL,
    PRIMARY KEY (project_id, operation_id),
    KEY ix_gallery_receipt_cleanup (project_id,committed_at),
    CONSTRAINT fk_gallery_receipt_project FOREIGN KEY (project_id) REFERENCES project(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
