-- Revisit outstanding BOM matches recorded before pending and effective plans supported automatic additions.
INSERT INTO material_validation_work(project_id)
SELECT DISTINCT p.project_id
FROM project_validation_plan p
JOIN material_validation_history h ON h.project_id = p.project_id
WHERE p.state IN ('PendingApproval', 'Effective')
  AND NOT EXISTS (SELECT 1 FROM project_validation_plan newer
                  WHERE newer.project_id = p.project_id AND newer.revision_number > p.revision_number)
  AND NOT EXISTS (SELECT 1 FROM project_validation_plan_item i
                  WHERE i.plan_id = p.id AND i.catalog_item_id = h.catalog_item_id)
ON DUPLICATE KEY UPDATE project_id = material_validation_work.project_id;
