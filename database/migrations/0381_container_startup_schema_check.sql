-- Runtime identities verify that the repository matches their binary before serving.
SET LOCAL ROLE sqlobserver_migrator;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '5min';
SET LOCAL TIME ZONE 'UTC';
GRANT SELECT (migration_number, migration_name, sha256) ON system.schema_migration
    TO sqlobserver_server, sqlobserver_collector;
