-- 已配置的环境通过权限中心退役此角色。新装不再提供该预置。
DELETE definition, permission
FROM role_definition AS definition
LEFT JOIN role_permission AS permission ON permission.role_code = definition.role_code
WHERE definition.role_code = 'DrawingReviewer'
  AND definition.is_system = 1
  AND NOT EXISTS (SELECT 1 FROM pdm_user)
  AND NOT EXISTS (SELECT 1 FROM pdm_system_setting WHERE setting_key = 'authorization_center_v1');
