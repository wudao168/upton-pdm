CREATE TABLE IF NOT EXISTS cycle_time_scheme (
    company_id BINARY(16) NOT NULL,
    id BINARY(16) NOT NULL,
    project_number VARCHAR(160) NOT NULL,
    project_name VARCHAR(255) NOT NULL,
    customer VARCHAR(255) NOT NULL,
    product_name VARCHAR(255) NOT NULL,
    required_cycle_time VARCHAR(128) NOT NULL,
    author VARCHAR(255) NOT NULL,
    saved_at DATETIME(6) NOT NULL,
    saved_by BINARY(16) NOT NULL,
    content_hash BINARY(32) NOT NULL,
    scheme_json LONGTEXT NOT NULL,
    PRIMARY KEY (company_id, id),
    KEY ix_cycle_time_scheme_history (company_id, saved_at DESC, id DESC)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
