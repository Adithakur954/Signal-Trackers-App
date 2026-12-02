-- Run once per regional database before enabling production LTE bridge saves.
-- These indexes make the replace-by-project/region delete bounded and predictable.

SET @geo_index_exists := (
    SELECT COUNT(*)
    FROM (
        SELECT index_name
        FROM information_schema.statistics
        WHERE table_schema = DATABASE()
          AND table_name = 'lte_prediction_geo_features'
        GROUP BY index_name
        HAVING MAX(CASE WHEN seq_in_index = 1 AND column_name = 'project_id' THEN 1 ELSE 0 END) = 1
           AND MAX(CASE WHEN seq_in_index = 2 AND column_name = 'region' THEN 1 ELSE 0 END) = 1
    ) AS matching_geo_indexes
);
SET @geo_index_sql := IF(
    @geo_index_exists = 0,
    'CREATE INDEX ix_lte_prediction_geo_features_project_region ON lte_prediction_geo_features (project_id, region)',
    'SELECT 1'
);
PREPARE geo_index_statement FROM @geo_index_sql;
EXECUTE geo_index_statement;
DEALLOCATE PREPARE geo_index_statement;

SET @baseline_index_exists := (
    SELECT COUNT(*)
    FROM information_schema.statistics
    WHERE table_schema = DATABASE()
      AND table_name = 'lte_prediction_baseline_results'
      AND seq_in_index = 1
      AND column_name = 'project_id'
);
SET @baseline_index_sql := IF(
    @baseline_index_exists = 0,
    'CREATE INDEX ix_lte_prediction_baseline_project ON lte_prediction_baseline_results (project_id)',
    'SELECT 1'
);
PREPARE baseline_index_statement FROM @baseline_index_sql;
EXECUTE baseline_index_statement;
DEALLOCATE PREPARE baseline_index_statement;
