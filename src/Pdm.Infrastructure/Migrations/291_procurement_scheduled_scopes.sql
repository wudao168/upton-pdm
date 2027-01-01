ALTER TABLE u9_procurement_read_page ADD COLUMN read_slot TINYINT UNSIGNED NOT NULL DEFAULT 1;
CREATE INDEX ix_u9_procurement_read_page_slot ON u9_procurement_read_page(read_slot, cycle_id);
ALTER TABLE u9_procurement_sync_run ADD COLUMN document_band TINYINT UNSIGNED NOT NULL DEFAULT 0;
CREATE INDEX ix_u9_procurement_run_trigger_started ON u9_procurement_sync_run(trigger_kind, started_at);
