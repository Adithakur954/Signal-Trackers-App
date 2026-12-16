-- Match the atomic scenario replacement DELETE; scenario_id alone cannot bound it.
SET @optimized_save_index_exists := (
    SELECT COUNT(*) FROM (
        SELECT index_name FROM information_schema.statistics
        WHERE table_schema = DATABASE()
          AND table_name = 'lte_prediction_optimised_results'
        GROUP BY index_name
        HAVING MAX(CASE WHEN seq_in_index = 1 AND column_name = 'project_id' THEN 1 ELSE 0 END) = 1
           AND MAX(CASE WHEN seq_in_index = 2 AND column_name = 'public_scenario_id' THEN 1 ELSE 0 END) = 1
    ) AS matching_indexes
);
SET @optimized_save_index_sql := IF(
    @optimized_save_index_exists = 0,
    'ALTER TABLE lte_prediction_optimised_results ADD INDEX ix_lte_opt_project_public_scenario (project_id, public_scenario_id), ALGORITHM=INPLACE, LOCK=NONE',
    'SELECT 1'
);
PREPARE optimized_save_index_statement FROM @optimized_save_index_sql;
EXECUTE optimized_save_index_statement;
DEALLOCATE PREPARE optimized_save_index_statement;
