CREATE TABLE IF NOT EXISTS bom_release_watch (
    section VARCHAR(24) NOT NULL,
    resource_id BINARY(16) NOT NULL,
    row_version BIGINT NOT NULL,
    payload LONGTEXT NOT NULL,
    PRIMARY KEY (section, resource_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- Seed only once, even after a restart or an upgrade. Later projects start without the historical grace period.
INSERT IGNORE INTO bom_release_watch(section,resource_id,row_version,payload)
SELECT 'initial', UNHEX(REPEAT('00',16)), 1, JSON_OBJECT('At',DATE_FORMAT(UTC_TIMESTAMP(6),'%Y-%m-%dT%H:%i:%s.%fZ'));
