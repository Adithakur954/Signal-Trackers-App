CREATE TABLE IF NOT EXISTS clutter_datasets (
    id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    user_id INT NOT NULL,
    name VARCHAR(200) NOT NULL,
    priority INT NOT NULL DEFAULT 0,
    active_version_id BIGINT NULL,
    KEY ix_clutter_owner (user_id, priority, id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS clutter_dataset_versions (
    id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    dataset_id BIGINT NOT NULL,
    user_id INT NOT NULL,
    content_hash BINARY(32) NOT NULL,
    original_key VARCHAR(100) NOT NULL,
    raster_key VARCHAR(100) NOT NULL,
    source_name VARCHAR(255) NOT NULL,
    size_bytes BIGINT NOT NULL,
    resolution_m DOUBLE NOT NULL,
    metadata JSON NOT NULL,
    coverage GEOMETRY NOT NULL SRID 4326,
    created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    UNIQUE KEY ux_clutter_owner_content (user_id, content_hash),
    KEY ix_clutter_version_dataset (dataset_id),
    SPATIAL KEY sx_clutter_coverage (coverage),
    CONSTRAINT fk_clutter_version_dataset FOREIGN KEY (dataset_id) REFERENCES clutter_datasets(id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS clutter_imports (
    id CHAR(32) CHARACTER SET ascii NOT NULL PRIMARY KEY,
    user_id INT NOT NULL,
    target_dataset_id BIGINT NULL,
    status VARCHAR(16) NOT NULL DEFAULT 'queued',
    message VARCHAR(500) NULL,
    result_json JSON NULL,
    created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    KEY ix_clutter_import_queue (status, created_at),
    KEY ix_clutter_import_owner (user_id, created_at)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS antenna_patterns (
    id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    user_id INT NOT NULL,
    name VARCHAR(200) NOT NULL,
    content_hash BINARY(32) NOT NULL,
    pattern JSON NOT NULL,
    created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    UNIQUE KEY ux_antenna_owner_hash (user_id, content_hash)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS prediction_runs (
    id CHAR(32) CHARACTER SET ascii NOT NULL PRIMARY KEY,
    user_id INT NOT NULL,
    project_id BIGINT NOT NULL,
    antenna_pattern_id BIGINT NULL,
    parameters_json JSON NOT NULL,
    area_wkt MEDIUMTEXT NOT NULL,
    created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    KEY ix_prediction_run_owner (user_id, project_id),
    CONSTRAINT fk_prediction_run_antenna FOREIGN KEY (antenna_pattern_id) REFERENCES antenna_patterns(id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS prediction_run_clutter (
    run_id CHAR(32) CHARACTER SET ascii NOT NULL,
    version_id BIGINT NOT NULL,
    precedence INT NOT NULL,
    PRIMARY KEY (run_id, version_id),
    UNIQUE KEY ux_run_precedence (run_id, precedence),
    CONSTRAINT fk_run_clutter_run FOREIGN KEY (run_id) REFERENCES prediction_runs(id),
    CONSTRAINT fk_run_clutter_version FOREIGN KEY (version_id) REFERENCES clutter_dataset_versions(id)
) ENGINE=InnoDB;
