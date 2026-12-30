-- Approved from the formal brand inventory. Changes only the PLM catalog and alias mapping.
CREATE TABLE IF NOT EXISTS material_brand_alias (
  alias_key VARCHAR(160) COLLATE utf8mb4_0900_bin NOT NULL PRIMARY KEY,
  alias_name VARCHAR(160) NOT NULL,
  brand_id BINARY(16) NOT NULL,
  KEY ix_material_brand_alias_brand (brand_id),
  CONSTRAINT fk_material_brand_alias_brand FOREIGN KEY (brand_id) REFERENCES material_brand(id)
) DEFAULT CHARSET=utf8mb4;

CREATE TEMPORARY TABLE reviewed_brand_name (
  alias_name VARCHAR(160) COLLATE utf8mb4_0900_bin NOT NULL,
  canonical_name VARCHAR(160) COLLATE utf8mb4_0900_bin NOT NULL,
  alias_key VARCHAR(160) COLLATE utf8mb4_0900_bin GENERATED ALWAYS AS (UPPER(TRIM(alias_name))) STORED,
  PRIMARY KEY(alias_name),
  UNIQUE KEY ux_reviewed_brand_alias_key(alias_key)
);

INSERT INTO reviewed_brand_name(alias_name,canonical_name) VALUES
  (CONVERT(0x4f4d524f4ee2808c USING utf8mb4),CONVERT(0x4f4d524f4e USING utf8mb4)),
  (CONVERT(0xe6aca7e5a786e9be99 USING utf8mb4),CONVERT(0x4f4d524f4e USING utf8mb4)),
  (CONVERT(0xe8a5bfe997a8e5ad90 USING utf8mb4),CONVERT(0x5349454d454e53 USING utf8mb4)),
  (CONVERT(0xe7b1b3e6809de7b1b3 USING utf8mb4),CONVERT(0x4d4953554d49 USING utf8mb4)),
  (CONVERT(0xe4b889e88fb1 USING utf8mb4),CONVERT(0x4d495453554249534849 USING utf8mb4)),
  (CONVERT(0xe5bab7e88090e8a786 USING utf8mb4),CONVERT(0x434f474e4558 USING utf8mb4)),
  (CONVERT(0xe59fbae681a9e5a3ab USING utf8mb4),CONVERT(0x4b4559454e4345 USING utf8mb4)),
  (CONVERT(0xe58f91e982a3e7a791 USING utf8mb4),CONVERT(0x46414e5543 USING utf8mb4)),
  (CONVERT(0xe8a5bfe5858b USING utf8mb4),CONVERT(0x5349434b USING utf8mb4)),
  (CONVERT(0xe696bde88090e5beb7 USING utf8mb4),CONVERT(0x5343484e4549444552 USING utf8mb4)),
  (CONVERT(0xe69dbee4b88b USING utf8mb4),CONVERT(0x50414e41534f4e4943 USING utf8mb4)),
  (CONVERT(0xe88fb2e5b0bce5858be696af USING utf8mb4),CONVERT(0x50484f454e4958 USING utf8mb4)),
  (CONVERT(0xe6b4bee5858b USING utf8mb4),CONVERT(0x5041524b4552 USING utf8mb4)),
  (CONVERT(0xe58d9ae4b896 USING utf8mb4),CONVERT(0x424f534348 USING utf8mb4)),
  (CONVERT(0xe982a6e7bab3 USING utf8mb4),CONVERT(0x42414e4e4552 USING utf8mb4)),
  (CONVERT(0xe5808de58aa0e7a68f USING utf8mb4),CONVERT(0x5045505045524c2b4655434853 USING utf8mb4)),
  (CONVERT(0xe4b896e4bc9fe6b49be5858b USING utf8mb4),CONVERT(0x53574147454c4f4b USING utf8mb4)),
  (CONVERT(0xe88083e4b896e7be8e USING utf8mb4),CONVERT(0x4b4f534d454b USING utf8mb4)),
  (CONVERT(0xe5a881e59bbe USING utf8mb4),CONVERT(0x52495454414c USING utf8mb4)),
  (CONVERT(0xe5ae89e5a3abe883bd USING utf8mb4),CONVERT(0x455543484e4552 USING utf8mb4)),
  (CONVERT(0xe696bde8bf88e8b59b USING utf8mb4),CONVERT(0x5343484d455253414c USING utf8mb4)),
  (CONVERT(0xe6b2b9e7a094 USING utf8mb4),CONVERT(0x59554b454e USING utf8mb4)),
  (CONVERT(0xe5beb7e6b4be USING utf8mb4),CONVERT(0x444550524147 USING utf8mb4)),
  (CONVERT(0x44455052414720e5beb7e6b4be USING utf8mb4),CONVERT(0x444550524147 USING utf8mb4)),
  (CONVERT(0x4553544943e889bee696afe8bfaae5858b USING utf8mb4),CONVERT(0x4553544943 USING utf8mb4)),
  (CONVERT(0xe8afbae4bfa1 USING utf8mb4),CONVERT(0x4e4f5244534f4e USING utf8mb4)),
  (CONVERT(0xe88bb1e7a68fe5bab7 USING utf8mb4),CONVERT(0x494e4649434f4e USING utf8mb4)),
  (CONVERT(0xe5be97e588a9e68db7 USING utf8mb4),CONVERT(0x444154414c4f474943 USING utf8mb4)),
  (CONVERT(0xe697a5e7bdae USING utf8mb4),CONVERT(0x48494f4b49 USING utf8mb4)),
  (CONVERT(0xe69893e6a0bce696af USING utf8mb4),CONVERT(0x49475553 USING utf8mb4)),
  (CONVERT(0xe4b990e6b3b0 USING utf8mb4),CONVERT(0x4c4f4354495445 USING utf8mb4)),
  (CONVERT(0xe7bc86e699ae USING utf8mb4),CONVERT(0x4c415050 USING utf8mb4)),
  (CONVERT(0xe58fb2e999b6e6af94e5b094 USING utf8mb4),CONVERT(0x53544155424c49 USING utf8mb4)),
  (CONVERT(0xe698afe5beb7 USING utf8mb4),CONVERT(0x4b45595349474854 USING utf8mb4)),
  (CONVERT(0xe5ae89e68db7e4bca6 USING utf8mb4),CONVERT(0x4147494c454e54 USING utf8mb4)),
  (CONVERT(0xe688b4e5b094 USING utf8mb4),CONVERT(0x44454c4c USING utf8mb4)),
  (CONVERT(0xe4b88de4ba8ce8b68a USING utf8mb4),CONVERT(0x4e41434849 USING utf8mb4)),
  (CONVERT(0xe4b889e585b1 USING utf8mb4),CONVERT(0x53414e4b594f USING utf8mb4)),
  (CONVERT(0xe5ae9de5beb7 USING utf8mb4),CONVERT(0x4255524b455254 USING utf8mb4)),
  (CONVERT(0xe88bb1e6a0bce7b4a2e585b0 USING utf8mb4),CONVERT(0x494e474552534f4c4c2052414e44 USING utf8mb4)),
  (CONVERT(0xe5a5bde68fa1e9809f USING utf8mb4),CONVERT(0x48494f53 USING utf8mb4)),
  (CONVERT(0xe7a68fe7a684e5858b USING utf8mb4),CONVERT(0x464c554b45 USING utf8mb4)),
  (CONVERT(0xe6b5b7e5b094e69bbc USING utf8mb4),CONVERT(0x484552524d414e4e USING utf8mb4)),
  (CONVERT(0xe5928ce6b389 USING utf8mb4),CONVERT(0x49444543 USING utf8mb4)),
  (CONVERT(0xe99b85e9a9ace59388 USING utf8mb4),CONVERT(0x59414d414841 USING utf8mb4)),
  (CONVERT(0x494e4f56414e4345 USING utf8mb4),CONVERT(0xe6b187e5b79d USING utf8mb4)),
  (CONVERT(0x4348494e54 USING utf8mb4),CONVERT(0xe6ada3e6b3b0 USING utf8mb4)),
  (CONVERT(0x44454c495849 USING utf8mb4),CONVERT(0xe5beb7e58a9be8a5bf USING utf8mb4)),
  (CONVERT(0x454c434f USING utf8mb4),CONVERT(0xe5ae9ce7a791 USING utf8mb4)),
  (CONVERT(0xe696b0e58d8ee4b889efbc88483343efbc89 USING utf8mb4),CONVERT(0xe696b0e58d8ee4b889 USING utf8mb4)),
  (CONVERT(0x44616e696b6f72 USING utf8mb4),CONVERT(0xe4b8b9e5b0bce5858be5b094 USING utf8mb4)),
  (CONVERT(0x4954454348 USING utf8mb4),CONVERT(0xe889bee5beb7e5858be696af USING utf8mb4)),
  (CONVERT(0xe69886e5b1b1e680a1e59088e8bebee699bae883bd USING utf8mb4),CONVERT(0xe680a1e59088e8bebe USING utf8mb4)),
  (CONVERT(0xe4b88ae993b6 USING utf8mb4),CONVERT(0x484957494e USING utf8mb4)),
  (CONVERT(0xe4ba9ae5beb7e5aea2 USING utf8mb4),CONVERT(0x414952544143 USING utf8mb4)),
  (CONVERT(0xe585a8e79083e4bca0e58aa8 USING utf8mb4),CONVERT(0x544249 USING utf8mb4)),
  (CONVERT(0x414456414e54454348 USING utf8mb4),CONVERT(0xe7a094e58d8e USING utf8mb4)),
  (CONVERT(0x44454c5441 USING utf8mb4),CONVERT(0xe58fb0e8bebe USING utf8mb4));

-- These spelling variants were checked against the formal material models.
-- Leave CONGEX, MISIMI, NANNER and PAKER separate pending item-level evidence.
INSERT INTO reviewed_brand_name(alias_name,canonical_name) VALUES
  ('MISUM','MISUMI'),
  ('MISUNI','MISUMI'),
  ('MISIUMI','MISUMI'),
  ('MISUSMI','MISUMI'),
  ('MUSUMI','MISUMI'),
  ('HONEWELL','HONEYWELL'),
  ('HONEYWALL','HONEYWELL'),
  ('ORMON','OMRON'),
  ('OMROM','OMRON'),
  ('FSETO','FESTO'),
  ('FEISTO','FESTO'),
  ('FETSO','FESTO'),
  ('HIIWN','HIWIN'),
  ('HIMIN','HIWIN'),
  ('AIRTCA','AIRTAC'),
  ('RITUAL','RITTAL'),
  ('KERENCE','KEYENCE'),
  ('MITSUBISH','MITSUBISHI'),
  ('INOVANVE',CONVERT(0xe6b187e5b79d USING utf8mb4)),
  ('UTPON','UPTON');

UPDATE material_brand SET name=UPPER(TRIM(name)),row_version=row_version+1
WHERE BINARY name<>BINARY UPPER(TRIM(name));

INSERT INTO material_brand(id,name,is_active,previous_names,row_version)
SELECT UUID_TO_BIN(UUID()), candidate.canonical_name, 1, JSON_ARRAY(), 1
FROM (SELECT DISTINCT canonical_name FROM reviewed_brand_name) candidate
ON DUPLICATE KEY UPDATE material_brand.id=material_brand.id;

INSERT INTO material_brand(id,name,is_active,previous_names,row_version)
SELECT UUID_TO_BIN(UUID()), candidate.name, 1, JSON_ARRAY(), 1 FROM (
  SELECT DISTINCT UPPER(TRIM(m.brand)) COLLATE utf8mb4_0900_bin AS name
  FROM material_master m
  WHERE m.approval_status='Approved' AND m.is_archived=0 AND CHAR_LENGTH(TRIM(m.brand)) BETWEEN 1 AND 160
    AND NOT EXISTS (SELECT 1 FROM reviewed_brand_name r WHERE r.alias_key=UPPER(TRIM(m.brand)) COLLATE utf8mb4_0900_bin)
) candidate
ON DUPLICATE KEY UPDATE material_brand.id=material_brand.id;

INSERT INTO material_brand_alias(alias_key,alias_name,brand_id)
SELECT UPPER(TRIM(b.name)),b.name,b.id FROM material_brand b
ON DUPLICATE KEY UPDATE material_brand_alias.alias_key=material_brand_alias.alias_key;

INSERT INTO material_brand_alias(alias_key,alias_name,brand_id)
SELECT UPPER(TRIM(previous.name)),TRIM(previous.name),b.id FROM material_brand b
JOIN JSON_TABLE(b.previous_names,'$[*]' COLUMNS(name VARCHAR(160) PATH '$')) previous
WHERE CHAR_LENGTH(TRIM(previous.name)) BETWEEN 1 AND 160
ON DUPLICATE KEY UPDATE material_brand_alias.alias_key=material_brand_alias.alias_key;

INSERT INTO material_brand_alias(alias_key,alias_name,brand_id)
SELECT UPPER(TRIM(r.alias_name)),r.alias_name,b.id FROM reviewed_brand_name r
JOIN material_brand b ON BINARY b.name=BINARY r.canonical_name
ON DUPLICATE KEY UPDATE material_brand_alias.alias_name=VALUES(alias_name),material_brand_alias.brand_id=VALUES(brand_id);

DROP TEMPORARY TABLE reviewed_brand_name;

CREATE TRIGGER IF NOT EXISTS material_brand_collect_import_insert AFTER INSERT ON material_master
FOR EACH ROW INSERT INTO material_brand(id,name,is_active,previous_names,row_version)
SELECT UUID_TO_BIN(UUID()),UPPER(TRIM(NEW.brand)),1,JSON_ARRAY(),1 FROM DUAL
WHERE NEW.source_system='U9C' AND NEW.approval_status='Approved' AND NEW.is_archived=0
  AND CHAR_LENGTH(TRIM(NEW.brand)) BETWEEN 1 AND 160
  AND NOT EXISTS(SELECT 1 FROM material_brand_alias WHERE alias_key=UPPER(TRIM(NEW.brand)) COLLATE utf8mb4_0900_bin)
ON DUPLICATE KEY UPDATE id=material_brand.id;

CREATE TRIGGER IF NOT EXISTS material_brand_collect_import_update AFTER UPDATE ON material_master
FOR EACH ROW INSERT INTO material_brand(id,name,is_active,previous_names,row_version)
SELECT UUID_TO_BIN(UUID()),UPPER(TRIM(NEW.brand)),1,JSON_ARRAY(),1 FROM DUAL
WHERE NEW.source_system='U9C' AND NEW.approval_status='Approved' AND NEW.is_archived=0
  AND (NOT (BINARY NEW.brand <=> BINARY OLD.brand) OR OLD.approval_status<>'Approved' OR OLD.is_archived<>0)
  AND CHAR_LENGTH(TRIM(NEW.brand)) BETWEEN 1 AND 160
  AND NOT EXISTS(SELECT 1 FROM material_brand_alias WHERE alias_key=UPPER(TRIM(NEW.brand)) COLLATE utf8mb4_0900_bin)
ON DUPLICATE KEY UPDATE id=material_brand.id;
