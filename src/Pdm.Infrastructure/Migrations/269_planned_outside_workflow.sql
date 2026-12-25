-- 已配置标准件审批时仅复制一次，保留节点、条件分支、抄送和代批设置。
-- 未单独配置标准件审批的旧环境和新装环境按领域层的默认流程初始化。
UPDATE pdm_system_setting
SET setting_value = JSON_SET(setting_value, '$.plannedOutsidePurchase',
    JSON_SET(JSON_EXTRACT(setting_value, '$.standard'),
        '$.code', 'planned-outside-purchase', '$.name', '计划外购买审批', '$.version', 1)),
    updated_at = UTC_TIMESTAMP(6)
WHERE setting_key = 'release_approval_workflows'
    AND CASE WHEN JSON_VALID(setting_value) THEN
        JSON_TYPE(JSON_EXTRACT(setting_value, '$.standard')) = 'OBJECT'
        AND COALESCE(JSON_TYPE(JSON_EXTRACT(setting_value, '$.plannedOutsidePurchase')), 'NULL') = 'NULL'
    ELSE FALSE END;
