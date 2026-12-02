-- Independently disable new remote gateway requests while preserving local MCP and collector activity.
SET LOCAL ROLE sqlobserver_migrator;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '5min';
SET LOCAL TIME ZONE 'UTC';

CREATE TABLE control.gateway_admission (
    singleton boolean PRIMARY KEY CHECK (singleton),
    enabled boolean NOT NULL,
    revision bigint NOT NULL CHECK (revision BETWEEN 0 AND 9007199254740991)
);
INSERT INTO control.gateway_admission VALUES (true, false, 0);
REVOKE ALL ON control.gateway_admission FROM PUBLIC, sqlobserver_server, sqlobserver_collector, sqlobserver_auditor;

CREATE FUNCTION control.read_gateway_admission() RETURNS TABLE(enabled boolean, revision bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $read$
    SELECT g.enabled,g.revision FROM control.gateway_admission g WHERE g.singleton
$read$;

CREATE FUNCTION control.set_gateway_admission(p_enabled boolean,p_expected bigint,p_allowed boolean,p_actor text,p_correlation uuid)
RETURNS text LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $set$
DECLARE previous control.gateway_admission%ROWTYPE; result text; next_revision bigint;
BEGIN
    IF p_actor IS NULL OR length(p_actor) > 184 OR p_actor !~ '^S-1-[0-9]+(-[0-9]+)+$'
       OR p_correlation IS NULL OR p_correlation = '00000000-0000-0000-0000-000000000000'
       OR p_enabled IS NULL OR p_allowed IS NULL OR p_expected IS NULL OR p_expected NOT BETWEEN 0 AND 9007199254740991 THEN
        RAISE EXCEPTION 'Invalid admission command' USING ERRCODE='22023';
    END IF;
    SELECT * INTO STRICT previous FROM control.gateway_admission WHERE singleton FOR UPDATE;
    next_revision := previous.revision;
    IF NOT p_allowed THEN result := 'denied';
    ELSIF p_enabled = previous.enabled THEN result := 'unchanged';
    ELSIF p_expected <> previous.revision THEN result := 'conflict';
    ELSE
        next_revision := previous.revision + 1;
        UPDATE control.gateway_admission SET enabled=p_enabled, revision=next_revision WHERE singleton;
        result := 'applied';
    END IF;
    INSERT INTO audit.activity(activity_id,actor_kind,actor_identifier,action_name,authorization_result,
        outcome,subject_kind,subject_identifier,correlation_id,safe_details)
    VALUES(gen_random_uuid(),'user',p_actor,'control.gateway_admission',CASE WHEN p_allowed THEN 'allowed' ELSE 'denied' END,
        CASE result WHEN 'denied' THEN 'rejected' WHEN 'conflict' THEN 'conflict' ELSE 'succeeded' END,
        'integration','azure_mcp',p_correlation,jsonb_build_object('previous',previous.enabled,'requested',p_enabled,
        'expected_revision',p_expected,'result_revision',next_revision,'result',result));
    RETURN result;
END
$set$;
REVOKE ALL ON FUNCTION control.read_gateway_admission(), control.set_gateway_admission(boolean,bigint,boolean,text,uuid)
    FROM PUBLIC, sqlobserver_server, sqlobserver_collector, sqlobserver_auditor;
GRANT EXECUTE ON FUNCTION control.read_gateway_admission(), control.set_gateway_admission(boolean,bigint,boolean,text,uuid)
    TO sqlobserver_server;
