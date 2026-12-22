CREATE TABLE IF NOT EXISTS standard_library_material_note (
    material_id BINARY(16) NOT NULL PRIMARY KEY,
    remark VARCHAR(2000) NOT NULL,
    CONSTRAINT fk_standard_library_material_note_material
        FOREIGN KEY (material_id) REFERENCES material_master(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
