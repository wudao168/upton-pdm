CREATE TABLE IF NOT EXISTS release_review_clock (
    actor VARCHAR(128) NOT NULL PRIMARY KEY,
    cursor_json JSON NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS release_review_progress (
    task_id BINARY(16) NOT NULL,
    actor VARCHAR(128) NOT NULL,
    ledger_json JSON NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (task_id, actor)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
