CREATE TABLE IF NOT EXISTS notification_popup_state (
    company_id BINARY(16) NOT NULL,
    user_id BINARY(16) NOT NULL,
    notification_id BINARY(16) NOT NULL COMMENT '全零标识记录本公司账号首次启用常驻提醒的时间',
    opened_at DATETIME(6) NOT NULL,
    dismissed_at DATETIME(6) NULL,
    synthetic_project_id BINARY(16) NULL COMMENT '未发布物料等动态提醒的项目，普通通知从原记录读取',
    PRIMARY KEY (company_id, user_id, notification_id),
    KEY ix_notification_popup_open (company_id, user_id, dismissed_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
