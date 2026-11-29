SELECT json_build_object(
    'capturedAt', now(),
    'database', datname,
    'activeConnections', numbackends,
    'transactionsCommitted', xact_commit,
    'transactionsRolledBack', xact_rollback,
    'blocksRead', blks_read,
    'bufferCacheHits', blks_hit,
    'tuplesInserted', tup_inserted,
    'tuplesUpdated', tup_updated,
    'deadlocks', deadlocks,
    'blockReadMilliseconds', blk_read_time,
    'blockWriteMilliseconds', blk_write_time,
    'ioTimingEnabled', current_setting('track_io_timing'),
    'databaseBytes', pg_database_size(datname)
)
FROM pg_stat_database
WHERE datname = current_database();
