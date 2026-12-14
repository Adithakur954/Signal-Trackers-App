-- Apply to each regional database. ALTER may rebuild or lock these tables.
-- Both import paths copy the original BLER text into neighbour rows.
ALTER TABLE tbl_network_log MODIFY COLUMN bler TEXT NULL;
ALTER TABLE tbl_network_log_neighbour MODIFY COLUMN bler TEXT NULL;

SELECT TABLE_NAME, COLUMN_NAME, COLUMN_TYPE, CHARACTER_MAXIMUM_LENGTH
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME IN ('tbl_network_log', 'tbl_network_log_neighbour')
  AND COLUMN_NAME = 'bler';
