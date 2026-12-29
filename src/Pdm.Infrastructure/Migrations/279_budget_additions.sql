-- The budget and its immutable versions contain the history. Keep only open work in the inbox index.
CREATE TABLE IF NOT EXISTS project_budget_adjustment_work (
    project_id BINARY(16) NOT NULL PRIMARY KEY,
    company_id BINARY(16) NOT NULL,
    payload_json JSON NOT NULL,
    INDEX ix_budget_adjustment_company (company_id),
    FOREIGN KEY (project_id) REFERENCES project_budget(project_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS project_budget_addition_file (
    project_id BINARY(16) NOT NULL,
    entry_id BINARY(16) NOT NULL,
    content MEDIUMBLOB NOT NULL,
    PRIMARY KEY (project_id, entry_id),
    FOREIGN KEY (project_id) REFERENCES project_budget(project_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
