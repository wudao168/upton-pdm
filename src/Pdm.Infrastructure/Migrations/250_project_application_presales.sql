CREATE TABLE IF NOT EXISTS project_application_presales_upload (
    id BINARY(16) NOT NULL PRIMARY KEY,
    company_id BINARY(16) NOT NULL,
    applicant VARCHAR(100) NOT NULL,
    application_id BINARY(16) NULL,
    uploaded_at DATETIME(6) NOT NULL,
    payload_json JSON NOT NULL,
    KEY ix_application_presales_unbound (application_id, uploaded_at),
    CONSTRAINT fk_project_application_presales FOREIGN KEY (application_id) REFERENCES project_application(id) ON DELETE RESTRICT
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
