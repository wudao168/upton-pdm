CREATE TABLE IF NOT EXISTS notification_reminder_preference (
    company_id CHAR(36) CHARACTER SET ascii NOT NULL,
    channel VARCHAR(24) CHARACTER SET ascii NOT NULL,
    user_id CHAR(36) CHARACTER SET ascii NOT NULL COMMENT '全零标识表示公司默认设置',
    rule_json JSON NULL COMMENT '个人设置为NULL时使用公司默认',
    row_version BIGINT NOT NULL,
    PRIMARY KEY (company_id, channel, user_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
