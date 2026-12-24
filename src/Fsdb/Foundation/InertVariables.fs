/// MySQL 8.4 variables that fsdb reports without acting on them.
///
/// Clients and migrations read or set these while connecting. Accepting them
/// does not change fsdb's behavior: tuning values are stored and reported, and
/// `Fixed` values and switches describe behavior that has only its default here. Names and
/// defaults come from MySQL 8.4.13 with the binary log disabled.
module Fsdb.InertVariables

type Scope =
    | SessionAndGlobal
    | GlobalOnly
    | ReadOnly

type Kind =
    | Boolean
    | Integer of minimum: int64 * maximum: uint64
    | Text
    /// Comma-separated `name=on|off` switches, assigned individually.
    | Flags
    /// A setting whose other values would need behavior fsdb lacks.
    | Fixed
    | FixedSwitch

type Variable =
    { Name: string
      Kind: Kind
      Default: string }

let private sessionAndGlobal =
    [ "auto_increment_offset", Fixed, "1"
      "big_tables", FixedSwitch, "OFF"
      "binlog_direct_non_transactional_updates", Boolean, "OFF"
      "binlog_row_image", Text, "FULL"
      "binlog_row_value_options", Text, ""
      "binlog_rows_query_log_events", Boolean, "OFF"
      "binlog_transaction_compression", Boolean, "OFF"
      "binlog_transaction_compression_level_zstd", Integer(1L, 22UL), "3"
      "bulk_insert_buffer_size", Integer(0L, 18446744073709551615UL), "8388608"
      "character_set_filesystem", Fixed, "binary"
      "connection_memory_chunk_size", Integer(1L, 536870912UL), "8192"
      "connection_memory_limit", Fixed, "18446744073709551615"
      "default_collation_for_utf8mb4", Fixed, "utf8mb4_0900_ai_ci"
      "default_table_encryption", FixedSwitch, "OFF"
      "default_tmp_storage_engine", Fixed, "InnoDB"
      "end_markers_in_json", Boolean, "OFF"
      "eq_range_index_dive_limit", Integer(0L, 4294967295UL), "200"
      "explain_format", Fixed, "TRADITIONAL"
      "explain_json_format_version", Integer(1L, 2UL), "1"
      "explicit_defaults_for_timestamp", FixedSwitch, "ON"
      "generated_random_password_length", Integer(5L, 255UL), "20"
      "global_connection_memory_tracking", Boolean, "OFF"
      "histogram_generation_max_mem_size", Integer(1000000L, 18446744073709551615UL), "20000000"
      "innodb_ddl_buffer_size", Integer(65536L, 4294967295UL), "1048576"
      "innodb_ddl_threads", Integer(1L, 64UL), "4"
      "innodb_parallel_read_threads", Integer(1L, 256UL), "4"
      "innodb_strict_mode", FixedSwitch, "ON"
      "innodb_table_locks", FixedSwitch, "ON"
      "internal_tmp_mem_storage_engine", Text, "TempTable"
      "join_buffer_size", Integer(128L, 18446744073709551488UL), "262144"
      "keep_files_on_create", FixedSwitch, "OFF"
      "lc_messages", Text, "en_US"
      "low_priority_updates", FixedSwitch, "OFF"
      "max_delayed_threads", Integer(0L, 16384UL), "20"
      "max_insert_delayed_threads", Integer(0L, 16384UL), "20"
      "max_join_size", Fixed, "18446744073709551615"
      "max_length_for_sort_data", Fixed, "4096"
      "max_seeks_for_key", Fixed, "18446744073709551615"
      "max_sort_length", Fixed, "1024"
      "min_examined_row_limit", Fixed, "0"
      "myisam_sort_buffer_size", Integer(4096L, 18446744073709551615UL), "8388608"
      "myisam_stats_method", Text, "nulls_unequal"
      "net_retry_count", Integer(1L, 18446744073709551615UL), "10"
      "old_alter_table", Boolean, "OFF"
      "optimizer_max_subgraph_pairs", Integer(1L, 2147483647UL), "100000"
      "optimizer_prune_level", Integer(0L, 1UL), "1"
      "optimizer_search_depth", Integer(0L, 62UL), "62"
      "optimizer_switch", Flags, "index_merge=on,index_merge_union=on,index_merge_sort_union=on,index_merge_intersection=on,engine_condition_pushdown=on,index_condition_pushdown=on,mrr=on,mrr_cost_based=on,block_nested_loop=on,batched_key_access=off,materialization=on,semijoin=on,loosescan=on,firstmatch=on,duplicateweedout=on,subquery_materialization_cost_based=on,use_index_extensions=on,condition_fanout_filter=on,derived_merge=on,use_invisible_indexes=off,skip_scan=on,hash_join=on,subquery_to_derived=off,prefer_ordering_index=on,hypergraph_optimizer=off,derived_condition_pushdown=on,hash_set_operations=on"
      "optimizer_trace", Fixed, "enabled=off,one_line=off"
      "optimizer_trace_features", Text, "greedy_search=on,range_optimizer=on,dynamic_range=on,repeated_subselect=on"
      "optimizer_trace_limit", Integer(0L, 9223372036854775807UL), "1"
      "optimizer_trace_max_mem_size", Integer(0L, 18446744073709551615UL), "1048576"
      "optimizer_trace_offset", Integer(-9223372036854775808L, 9223372036854775807UL), "-1"
      "parser_max_mem_size", Integer(10000000L, 18446744073709551615UL), "18446744073709551615"
      "preload_buffer_size", Integer(1024L, 1073741824UL), "32768"
      "print_identified_with_as_hex", FixedSwitch, "OFF"
      "profiling", Boolean, "OFF"
      "profiling_history_size", Integer(0L, 100UL), "15"
      "query_alloc_block_size", Integer(1024L, 4294966272UL), "8192"
      "query_prealloc_size", Integer(8192L, 18446744073709550592UL), "8192"
      "range_alloc_block_size", Integer(4096L, 4294966272UL), "4096"
      "range_optimizer_max_mem_size", Integer(0L, 18446744073709551615UL), "8388608"
      "read_buffer_size", Integer(8192L, 2147479552UL), "131072"
      "read_rnd_buffer_size", Integer(1L, 2147483647UL), "262144"
      "select_into_buffer_size", Fixed, "131072"
      "select_into_disk_sync", Boolean, "OFF"
      "select_into_disk_sync_delay", Integer(0L, 31536000UL), "0"
      "session_track_gtids", Fixed, "OFF"
      "set_operations_buffer_size", Integer(16384L, 18446744073709551488UL), "262144"
      "show_create_table_verbosity", FixedSwitch, "OFF"
      "show_gipk_in_create_table_and_information_schema", FixedSwitch, "ON"
      "sort_buffer_size", Integer(32768L, 18446744073709551615UL), "262144"
      "sql_auto_is_null", FixedSwitch, "OFF"
      "sql_big_selects", FixedSwitch, "ON"
      "sql_buffer_result", FixedSwitch, "OFF"
      "sql_log_off", Boolean, "OFF"
      "sql_quote_show_create", FixedSwitch, "ON"
      "sql_require_primary_key", FixedSwitch, "OFF"
      "sql_warnings", Boolean, "OFF"
      "terminology_use_previous", Fixed, "NONE"
      "updatable_views_with_limit", Fixed, "YES"
      "windowing_use_high_precision", FixedSwitch, "ON"
      "xa_detach_on_prepare", FixedSwitch, "ON" ]

let private globalOnly =
    [ "automatic_sp_privileges", Boolean, "ON"
      "binlog_cache_size", Integer(4096L, 18446744073709547520UL), "32768"
      "binlog_checksum", Text, "CRC32"
      "binlog_encryption", Boolean, "OFF"
      "binlog_error_action", Text, "ABORT_SERVER"
      "binlog_expire_logs_auto_purge", Boolean, "ON"
      "binlog_expire_logs_seconds", Integer(0L, 4294967295UL), "2592000"
      "binlog_group_commit_sync_delay", Integer(0L, 1000000UL), "0"
      "binlog_group_commit_sync_no_delay_count", Integer(0L, 100000UL), "0"
      "binlog_max_flush_queue_time", Integer(0L, 100000UL), "0"
      "binlog_order_commits", Boolean, "ON"
      "binlog_row_metadata", Text, "MINIMAL"
      "binlog_stmt_cache_size", Integer(4096L, 18446744073709547520UL), "32768"
      "binlog_transaction_dependency_history_size", Integer(1L, 1000000UL), "25000"
      "check_proxy_users", FixedSwitch, "OFF"
      "concurrent_insert", Text, "AUTO"
      "delay_key_write", Boolean, "ON"
      "delayed_insert_limit", Integer(1L, 18446744073709551615UL), "100"
      "delayed_insert_timeout", Integer(1L, 31536000UL), "300"
      "delayed_queue_size", Integer(1L, 18446744073709551615UL), "1000"
      "enforce_gtid_consistency", Fixed, "OFF"
      "flush", FixedSwitch, "OFF"
      "flush_time", Integer(0L, 31536000UL), "0"
      "global_connection_memory_limit", Fixed, "18446744073709551615"
      "gtid_mode", Fixed, "OFF"
      "host_cache_size", Integer(0L, 65536UL), "279"
      "innodb_adaptive_flushing", Boolean, "ON"
      "innodb_adaptive_flushing_lwm", Integer(0L, 70UL), "10"
      "innodb_adaptive_hash_index", Boolean, "OFF"
      "innodb_adaptive_max_sleep_delay", Integer(0L, 1000000UL), "150000"
      "innodb_api_bk_commit_interval", Integer(1L, 1073741824UL), "5"
      "innodb_api_trx_level", Integer(0L, 3UL), "0"
      "innodb_autoextend_increment", Integer(1L, 1000UL), "64"
      "innodb_buffer_pool_dump_at_shutdown", Boolean, "ON"
      "innodb_buffer_pool_dump_now", Boolean, "OFF"
      "innodb_buffer_pool_dump_pct", Integer(1L, 100UL), "25"
      "innodb_buffer_pool_filename", Text, "ib_buffer_pool"
      "innodb_buffer_pool_in_core_file", Boolean, "OFF"
      "innodb_buffer_pool_load_abort", Boolean, "OFF"
      "innodb_buffer_pool_load_now", Boolean, "OFF"
      "innodb_change_buffer_max_size", Integer(0L, 50UL), "25"
      "innodb_change_buffering", Text, "none"
      "innodb_checksum_algorithm", Text, "crc32"
      "innodb_cmp_per_index_enabled", Boolean, "OFF"
      "innodb_commit_concurrency", Integer(0L, 1000UL), "0"
      "innodb_compression_failure_threshold_pct", Integer(0L, 100UL), "5"
      "innodb_compression_level", Integer(0L, 9UL), "6"
      "innodb_compression_pad_pct_max", Integer(0L, 75UL), "50"
      "innodb_concurrency_tickets", Integer(1L, 4294967295UL), "5000"
      "innodb_deadlock_detect", Boolean, "ON"
      "innodb_default_row_format", Text, "dynamic"
      "innodb_disable_sort_file_cache", Boolean, "OFF"
      "innodb_doublewrite", Boolean, "ON"
      "innodb_extend_and_initialize", Boolean, "ON"
      "innodb_fast_shutdown", Integer(0L, 2UL), "1"
      "innodb_fill_factor", Integer(10L, 100UL), "100"
      "innodb_flush_log_at_timeout", Integer(0L, 2700UL), "1"
      "innodb_flush_log_at_trx_commit", Integer(0L, 2UL), "1"
      "innodb_flush_neighbors", Integer(0L, 2UL), "0"
      "innodb_flush_sync", Boolean, "ON"
      "innodb_flushing_avg_loops", Integer(1L, 1000UL), "30"
      "innodb_fsync_threshold", Integer(0L, 18446744073709551615UL), "0"
      "innodb_idle_flush_pct", Integer(0L, 100UL), "100"
      "innodb_io_capacity", Integer(100L, 4294967295UL), "10000"
      "innodb_io_capacity_max", Integer(100L, 4294967295UL), "20000"
      "innodb_log_buffer_size", Integer(262144L, 4294967295UL), "67108864"
      "innodb_log_checksums", Boolean, "ON"
      "innodb_log_compressed_pages", Boolean, "ON"
      "innodb_log_spin_cpu_abs_lwm", Integer(0L, 4294967295UL), "80"
      "innodb_log_spin_cpu_pct_hwm", Integer(0L, 100UL), "50"
      "innodb_log_wait_for_flush_spin_hwm", Integer(0L, 4294967295UL), "400"
      "innodb_log_write_ahead_size", Integer(512L, 16384UL), "8192"
      "innodb_log_writer_threads", Boolean, "ON"
      "innodb_lru_scan_depth", Integer(100L, 4294967295UL), "1024"
      "innodb_max_dirty_pages_pct", Text, "90.000000"
      "innodb_max_dirty_pages_pct_lwm", Text, "10.000000"
      "innodb_max_purge_lag", Integer(0L, 4294967295UL), "0"
      "innodb_max_purge_lag_delay", Integer(0L, 10000000UL), "0"
      "innodb_max_undo_log_size", Integer(10485760L, 18446744073709551615UL), "1073741824"
      "innodb_monitor_disable", Text, ""
      "innodb_monitor_enable", Text, ""
      "innodb_monitor_reset", Text, ""
      "innodb_monitor_reset_all", Text, ""
      "innodb_old_blocks_pct", Integer(5L, 95UL), "37"
      "innodb_old_blocks_time", Integer(0L, 4294967295UL), "1000"
      "innodb_online_alter_log_max_size", Integer(65536L, 18446744073709551615UL), "134217728"
      "innodb_print_all_deadlocks", Boolean, "OFF"
      "innodb_print_ddl_logs", Boolean, "OFF"
      "innodb_purge_batch_size", Integer(1L, 5000UL), "300"
      "innodb_purge_rseg_truncate_frequency", Integer(1L, 128UL), "128"
      "innodb_random_read_ahead", Boolean, "OFF"
      "innodb_read_ahead_threshold", Integer(0L, 64UL), "56"
      "innodb_redo_log_archive_dirs", Text, ""
      "innodb_redo_log_capacity", Integer(8388608L, 549755813888UL), "104857600"
      "innodb_redo_log_encrypt", Boolean, "OFF"
      "innodb_replication_delay", Integer(0L, 4294967295UL), "0"
      "innodb_rollback_segments", Integer(1L, 128UL), "128"
      "innodb_segment_reserve_factor", Text, "12.500000"
      "innodb_spin_wait_delay", Integer(0L, 1000UL), "6"
      "innodb_spin_wait_pause_multiplier", Integer(0L, 100UL), "50"
      "innodb_stats_auto_recalc", Boolean, "ON"
      "innodb_stats_include_delete_marked", Boolean, "OFF"
      "innodb_stats_method", Text, "nulls_equal"
      "innodb_stats_on_metadata", Boolean, "OFF"
      "innodb_stats_persistent", Text, "ON"
      "innodb_stats_persistent_sample_pages", Integer(1L, 18446744073709551615UL), "20"
      "innodb_stats_transient_sample_pages", Integer(1L, 18446744073709551615UL), "8"
      "innodb_status_output", Boolean, "OFF"
      "innodb_status_output_locks", Boolean, "OFF"
      "innodb_sync_spin_loops", Integer(0L, 4294967295UL), "30"
      "innodb_thread_concurrency", Integer(0L, 1000UL), "0"
      "innodb_thread_sleep_delay", Integer(0L, 1000000UL), "10000"
      "innodb_undo_log_encrypt", Boolean, "OFF"
      "innodb_undo_log_truncate", Boolean, "ON"
      "innodb_undo_tablespaces", Integer(2L, 127UL), "2"
      "innodb_use_fdatasync", Boolean, "ON"
      "key_buffer_size", Integer(0L, 18446744073709547520UL), "8388608"
      "key_cache_age_threshold", Integer(100L, 18446744073709551600UL), "300"
      "key_cache_block_size", Integer(512L, 16384UL), "1024"
      "key_cache_division_limit", Integer(1L, 100UL), "100"
      "log_error_suppression_list", Text, ""
      "log_error_verbosity", Integer(1L, 3UL), "2"
      "log_queries_not_using_indexes", FixedSwitch, "OFF"
      "log_raw", FixedSwitch, "OFF"
      "log_slow_admin_statements", FixedSwitch, "OFF"
      "log_slow_extra", FixedSwitch, "OFF"
      "log_slow_replica_statements", FixedSwitch, "OFF"
      "log_slow_slave_statements", Boolean, "OFF"
      "log_statements_unsafe_for_binlog", Boolean, "ON"
      "log_throttle_queries_not_using_indexes", Fixed, "0"
      "log_timestamps", Fixed, "UTC"
      "master_verify_checksum", Boolean, "OFF"
      "max_binlog_cache_size", Integer(4096L, 18446744073709547520UL), "18446744073709547520"
      "max_binlog_size", Integer(4096L, 1073741824UL), "1073741824"
      "max_binlog_stmt_cache_size", Integer(4096L, 18446744073709547520UL), "18446744073709547520"
      "max_connect_errors", Integer(1L, 18446744073709551615UL), "100"
      "max_relay_log_size", Integer(0L, 1073741824UL), "0"
      "max_user_connections", Fixed, "0"
      "max_write_lock_count", Integer(1L, 18446744073709551615UL), "18446744073709551615"
      "myisam_data_pointer_size", Integer(2L, 7UL), "6"
      "myisam_max_sort_file_size", Integer(0L, 9223372036854775807UL), "9223372036853727232"
      "myisam_use_mmap", Boolean, "OFF"
      "mysql_native_password_proxy_users", Boolean, "OFF"
      "net_buffer_length", Integer(1024L, 1048576UL), "16384"
      "partial_revokes", FixedSwitch, "OFF"
      "regexp_stack_limit", Fixed, "8000000"
      "regexp_time_limit", Fixed, "32"
      "replica_allow_batching", Boolean, "ON"
      "replica_checkpoint_group", Integer(32L, 524280UL), "512"
      "replica_checkpoint_period", Integer(1L, 4294967295UL), "300"
      "replica_compressed_protocol", Boolean, "OFF"
      "replica_exec_mode", Text, "STRICT"
      "replica_max_allowed_packet", Integer(1024L, 1073741824UL), "1073741824"
      "replica_net_timeout", Integer(1L, 31536000UL), "60"
      "replica_parallel_type", Text, "LOGICAL_CLOCK"
      "replica_parallel_workers", Integer(0L, 1024UL), "4"
      "replica_pending_jobs_size_max", Integer(1024L, 18446744073709550592UL), "134217728"
      "replica_preserve_commit_order", Boolean, "ON"
      "replica_sql_verify_checksum", Boolean, "ON"
      "replica_transaction_retries", Integer(0L, 18446744073709551615UL), "10"
      "replica_type_conversions", Text, ""
      "replication_optimize_for_static_plugin_config", Boolean, "OFF"
      "replication_sender_observe_commit_only", Boolean, "OFF"
      "rpl_read_size", Integer(8192L, 18446744073709547520UL), "8192"
      "rpl_stop_replica_timeout", Integer(2L, 31536000UL), "31536000"
      "rpl_stop_slave_timeout", Integer(2L, 31536000UL), "31536000"
      "schema_definition_cache", Integer(256L, 524288UL), "256"
      "server_id", Integer(0L, 4294967295UL), "1"
      "slave_allow_batching", Boolean, "ON"
      "slave_checkpoint_group", Integer(32L, 524280UL), "512"
      "slave_checkpoint_period", Integer(1L, 4294967295UL), "300"
      "slave_compressed_protocol", Boolean, "OFF"
      "slave_exec_mode", Text, "STRICT"
      "slave_max_allowed_packet", Integer(1024L, 1073741824UL), "1073741824"
      "slave_net_timeout", Integer(1L, 31536000UL), "60"
      "slave_parallel_type", Text, "LOGICAL_CLOCK"
      "slave_parallel_workers", Integer(0L, 1024UL), "4"
      "slave_pending_jobs_size_max", Integer(1024L, 18446744073709550592UL), "134217728"
      "slave_preserve_commit_order", Boolean, "ON"
      "slave_sql_verify_checksum", Boolean, "ON"
      "slave_transaction_retries", Integer(0L, 18446744073709551615UL), "10"
      "slave_type_conversions", Text, ""
      "slow_launch_time", Integer(0L, 31536000UL), "2"
      "source_verify_checksum", Boolean, "OFF"
      "sql_replica_skip_counter", Fixed, "0"
      "sql_slave_skip_counter", Fixed, "0"
      "stored_program_cache", Integer(16L, 524288UL), "256"
      "stored_program_definition_cache", Integer(256L, 524288UL), "256"
      "sync_binlog", Integer(0L, 4294967295UL), "1"
      "sync_master_info", Integer(0L, 4294967295UL), "10000"
      "sync_relay_log", Integer(0L, 4294967295UL), "10000"
      "sync_relay_log_info", Integer(0L, 4294967295UL), "10000"
      "sync_source_info", Integer(0L, 4294967295UL), "10000"
      "table_definition_cache", Integer(400L, 524288UL), "2000"
      "table_encryption_privilege_check", FixedSwitch, "OFF"
      "table_open_cache", Integer(1L, 524288UL), "4000"
      "tablespace_definition_cache", Integer(256L, 524288UL), "256"
      "temptable_max_mmap", Integer(0L, 18446744073709551615UL), "0"
      "temptable_max_ram", Integer(2097152L, 18446744073709551615UL), "1073741824"
      "temptable_use_mmap", Boolean, "OFF"
      "thread_cache_size", Integer(0L, 16384UL), "9" ]

let private readOnly =
    [ "back_log", Integer(0L, 65535UL), "151"
      "binlog_gtid_simple_recovery", Boolean, "ON"
      "binlog_rotate_encryption_master_key_at_startup", Boolean, "OFF"
      "binlog_row_event_max_size", Integer(256L, 18446744073709551360UL), "8192"
      "character_set_system", Text, "utf8mb3"
      "core_file", Boolean, "OFF"
      "create_admin_listener_thread", Boolean, "OFF"
      "disabled_storage_engines", Text, ""
      "disconnect_on_expired_password", Boolean, "ON"
      "innodb_adaptive_hash_index_parts", Integer(1L, 512UL), "8"
      "innodb_api_disable_rowlock", Boolean, "OFF"
      "innodb_api_enable_binlog", Boolean, "OFF"
      "innodb_api_enable_mdl", Boolean, "OFF"
      "innodb_autoinc_lock_mode", Integer(0L, 2UL), "2"
      "innodb_buffer_pool_chunk_size", Integer(1048576L, 144115188075855871UL), "134217728"
      "innodb_buffer_pool_instances", Integer(0L, 64UL), "1"
      "innodb_buffer_pool_load_at_startup", Boolean, "ON"
      "innodb_dedicated_server", Boolean, "OFF"
      "innodb_doublewrite_batch_size", Integer(0L, 256UL), "0"
      "innodb_doublewrite_files", Integer(1L, 256UL), "2"
      "innodb_doublewrite_pages", Integer(1L, 512UL), "128"
      "innodb_flush_method", Text, "O_DIRECT"
      "innodb_force_load_corrupted", Boolean, "OFF"
      "innodb_force_recovery", Integer(0L, 6UL), "0"
      "innodb_log_file_size", Integer(4194304L, 18446744073709551615UL), "50331648"
      "innodb_log_files_in_group", Integer(2L, 100UL), "2"
      "innodb_numa_interleave", Boolean, "ON"
      "innodb_open_files", Integer(0L, 2147483647UL), "4000"
      "innodb_page_cleaners", Integer(1L, 64UL), "1"
      "innodb_page_size", Integer(4096L, 65536UL), "16384"
      "innodb_purge_threads", Integer(1L, 32UL), "1"
      "innodb_read_io_threads", Integer(1L, 64UL), "4"
      "innodb_read_only", Boolean, "OFF"
      "innodb_rollback_on_timeout", Boolean, "OFF"
      "innodb_sort_buffer_size", Integer(65536L, 67108864UL), "1048576"
      "innodb_sync_array_size", Integer(1L, 1024UL), "1"
      "innodb_use_native_aio", Boolean, "ON"
      "innodb_validate_tablespace_paths", Boolean, "ON"
      "innodb_write_io_threads", Integer(1L, 64UL), "4"
      "large_files_support", Boolean, "ON"
      "locked_in_memory", Boolean, "OFF"
      "log_bin", Boolean, "OFF"
      "log_replica_updates", Boolean, "OFF"
      "log_slave_updates", Boolean, "OFF"
      "lower_case_file_system", Boolean, "OFF"
      "max_digest_length", Integer(0L, 1048576UL), "1024"
      "myisam_mmap_size", Integer(7L, 18446744073709551615UL), "18446744073709551615"
      "myisam_recover_options", Boolean, "OFF"
      "open_files_limit", Integer(0L, 4294967295UL), "20000"
      "replica_skip_errors", Boolean, "OFF"
      "skip_external_locking", Boolean, "ON"
      "skip_name_resolve", Boolean, "OFF"
      "skip_networking", Boolean, "OFF"
      "skip_replica_start", Boolean, "OFF"
      "skip_show_database", Boolean, "OFF"
      "skip_slave_start", Boolean, "OFF"
      "slave_skip_errors", Boolean, "OFF"
      "table_open_cache_instances", Integer(1L, 64UL), "16"
      "thread_handling", Text, "one-thread-per-connection"
      "thread_stack", Integer(131072L, 18446744073709550592UL), "1048576" ]

let all: Map<string, Scope * Variable> =
    [ SessionAndGlobal, sessionAndGlobal
      GlobalOnly, globalOnly
      ReadOnly, readOnly ]
    |> List.collect (fun (scope, variables) ->
        variables
        |> List.map (fun (name, kind, value) -> name, (scope, { Name = name; Kind = kind; Default = value })))
    |> Map.ofList

let private invalidValue name value =
    Error(1231, sprintf "Variable '%s' can't be set to the value of '%s'" name value)

let private mergeFlags name (current: string) (assigned: string) =
    let parse (text: string) =
        text.Split(',', System.StringSplitOptions.RemoveEmptyEntries ||| System.StringSplitOptions.TrimEntries)
        |> List.ofArray
        |> List.map (fun flag ->
            match flag.ToLowerInvariant().Split '=' with
            | [| key; ("on" | "off" | "default") as value |] -> Some(key, value)
            | _ -> None)

    let flags = parse current |> List.choose id
    let changes = parse assigned

    if changes |> List.exists (Option.forall (fun (key, _) -> flags |> List.exists (fst >> (=) key)) >> not)
       || List.contains None changes then
        invalidValue name assigned
    else
        let changes = changes |> List.choose id |> Map.ofList
        let _, variable = all.[name]
        let defaults = parse variable.Default |> List.choose id |> Map.ofList

        flags
        |> List.map (fun (key, value) ->
            let value =
                match Map.tryFind key changes with
                | Some "default" -> defaults.[key]
                | Some value -> value
                | None -> value
            key + "=" + value)
        |> String.concat ","
        |> Ok

/// Validates an assignment and returns its stored text with whether an
/// integer was moved into range.
let normalize name (current: string) (value: string) : Result<string * bool, int * string> =
    let _, variable = all.[name]

    match variable.Kind with
    | Boolean ->
        match value.Trim().ToUpperInvariant() with
        | "1" | "ON" | "TRUE" -> Ok("ON", false)
        | "0" | "OFF" | "FALSE" -> Ok("OFF", false)
        | _ -> invalidValue name value
    | Integer(minimum, maximum) ->
        match System.Numerics.BigInteger.TryParse value with
        | true, number ->
            let clamped = number |> max (bigint minimum) |> min (bigint maximum)
            Ok(string clamped, clamped <> number)
        | _ -> Error(1232, sprintf "Incorrect argument type to variable '%s'" name)
    | Text -> Ok(value, false)
    | Flags when value.Equals("default", System.StringComparison.OrdinalIgnoreCase) -> Ok(variable.Default, false)
    | Flags -> mergeFlags name current value |> Result.map (fun value -> value, false)
    | Fixed
    | FixedSwitch ->
        let canonical =
            match variable.Kind, value.Trim().ToUpperInvariant() with
            | FixedSwitch, ("1" | "TRUE") -> "ON"
            | FixedSwitch, ("0" | "FALSE") -> "OFF"
            | _, text -> text

        if canonical = variable.Default.ToUpperInvariant() then Ok(variable.Default, false)
        else Error(1235, sprintf "This version of fsdb doesn't yet support '%s = %s'" name value)

/// `@@name` returns numbers for integers and switches.
let isNumeric name =
    match Map.tryFind name all with
    | Some(_, { Kind = Boolean | Integer _ | FixedSwitch }) -> true
    | Some(_, { Kind = Fixed; Default = value }) -> value <> "" && value |> Seq.forall System.Char.IsAsciiDigit
    | _ -> false
