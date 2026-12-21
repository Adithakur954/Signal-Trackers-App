-- Cover explicit band discovery and EARFCN fallback for historical dashboard cards.
SET @band_lookup_index_exists := (
    SELECT COUNT(*) FROM information_schema.statistics
    WHERE table_schema = DATABASE()
      AND table_name = 'tbl_network_log'
      AND index_name = 'ix_dashboard_band_earfcn_session'
);
SET @band_lookup_index_sql := IF(
    @band_lookup_index_exists = 0,
    'ALTER TABLE tbl_network_log ADD INDEX ix_dashboard_band_earfcn_session (band, earfcn, session_id), ALGORITHM=INPLACE, LOCK=NONE',
    'SELECT 1'
);
PREPARE band_lookup_index_statement FROM @band_lookup_index_sql;
EXECUTE band_lookup_index_statement;
DEALLOCATE PREPARE band_lookup_index_statement;
