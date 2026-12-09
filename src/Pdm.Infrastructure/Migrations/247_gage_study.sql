CREATE TABLE IF NOT EXISTS gage_study (
    company_id BINARY(16) NOT NULL,
    owner_id BINARY(16) NOT NULL,
    id BINARY(16) NOT NULL,
    project_id BINARY(16) NULL,
    title VARCHAR(255) NOT NULL,
    author VARCHAR(255) NOT NULL,
    saved DATETIME(6) NOT NULL,
    content MEDIUMTEXT NOT NULL,
    PRIMARY KEY(company_id,owner_id,id),
    INDEX history(company_id,owner_id,saved DESC,id DESC)
);
